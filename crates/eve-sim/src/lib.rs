#![forbid(unsafe_code)]

//! One host at a time; its scenes, ships and sessions end when it disconnects or is replaced.

use std::future::{Future, pending};
use std::io::{self, IoSlice};
use std::sync::Arc;
use std::time::Duration;

use eve_net::frame::{FrameReader, write_all_vectored};
use eve_space::link::{DecodeError, Message, PROTOCOL_VERSION, kind};
use eve_space::sim::{POLL_HZ, Sim, Universe};
use tokio::io::{AsyncRead, AsyncWrite, AsyncWriteExt, ReadHalf, WriteHalf};
use tokio::time::{Instant, Interval, MissedTickBehavior, timeout, timeout_at};

/// The largest frame accepted (a ship's numbers are a few hundred bytes; this is generous).
const MAX_FRAME: usize = 1 << 20;
const MORE_FRAGMENTS: u32 = 1 << 31;
const HELLO_TIMEOUT: Duration = Duration::from_secs(5);
const WRITE_TIMEOUT: Duration = Duration::from_secs(5);

/// FILETIME ticks (100 ns) since 1601 at the moment of the call.
pub fn filetime_now() -> i64 {
    use std::time::{SystemTime, UNIX_EPOCH};
    const UNIX_EPOCH_TICKS: i64 = 116_444_736_000_000_000;
    let since_epoch = SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default();
    UNIX_EPOCH_TICKS + (since_epoch.as_nanos() / 100) as i64
}

async fn write_all<W: AsyncWrite + Unpin>(
    writer: &mut W,
    messages: &[Message],
    bytes: &mut Vec<u8>,
) -> io::Result<()> {
    const LARGE_NOTIFICATION_BYTES: usize = 256 * 1024;
    bytes.clear();
    let mut header = Vec::new();
    let mut deadline = None;
    for message in messages {
        let args = message.encode_notification_header(&mut header, LARGE_NOTIFICATION_BYTES);
        if let Some(args) = args.filter(|args| header.len() - 4 + args.len() <= MAX_FRAME) {
            let mut slices = [IoSlice::new(bytes), IoSlice::new(&header), IoSlice::new(args)];
            let deadline = *deadline.get_or_insert_with(|| Instant::now() + WRITE_TIMEOUT);
            write_before(deadline, write_all_vectored(writer, &mut slices)).await?;
            bytes.clear();
        } else {
            let start = bytes.len();
            message.encode_into(bytes);
            if bytes.len() - start - 4 > MAX_FRAME {
                fragment_in_place(bytes, start);
            }
        }
        header.clear();
    }
    if !bytes.is_empty() {
        let deadline = deadline.unwrap_or_else(|| Instant::now() + WRITE_TIMEOUT);
        write_before(deadline, writer.write_all(bytes)).await?;
    }
    // Do not pin a one-off oversized batch for the rest of the connection.
    if bytes.capacity() > MAX_FRAME {
        *bytes = Vec::new();
    }
    Ok(())
}

// Insert fragment headers from the end, leaving the already-encoded first payload and
// any preceding frames in place. Moving backwards preserves the remaining source bytes.
fn fragment_in_place(bytes: &mut Vec<u8>, start: usize) {
    let payload_start = start + 4;
    let payload_len = bytes.len() - payload_start;
    let fragments = payload_len.div_ceil(MAX_FRAME);
    bytes.resize(bytes.len() + (fragments - 1) * 4, 0);
    for index in (0..fragments).rev() {
        let offset = index * MAX_FRAME;
        let len = (payload_len - offset).min(MAX_FRAME);
        let source = payload_start + offset;
        let header = start + offset + index * 4;
        if index != 0 {
            bytes.copy_within(source..source + len, header + 4);
        }
        let more = if index + 1 < fragments { MORE_FRAGMENTS } else { 0 };
        bytes[header..header + 4].copy_from_slice(&((len as u32) | more).to_le_bytes());
    }
}

async fn write_before(deadline: Instant, write: impl Future<Output = io::Result<()>>) -> io::Result<()> {
    timeout_at(deadline, write)
        .await
        .map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "timed out writing to the host"))?
}

/// Handles one host stream until it closes or sends an invalid message.
/// `clock` returns FILETIME ticks for simulation updates.
pub async fn serve_connection<S, C>(stream: S, universe: Arc<Universe>, clock: C) -> io::Result<()>
where
    S: AsyncRead + AsyncWrite + Unpin,
    C: Fn() -> i64,
{
    serve_session(read_hello(stream).await?, universe, clock).await
}

type HostLink<S> = (FrameReader<ReadHalf<S>>, WriteHalf<S>);

async fn read_hello<S: AsyncRead + AsyncWrite + Unpin>(stream: S) -> io::Result<HostLink<S>> {
    let (reader, writer) = tokio::io::split(stream);
    let mut reader = FrameReader::new(reader, MAX_FRAME);

    // the host speaks first
    let hello = timeout(HELLO_TIMEOUT, reader.next())
        .await
        .map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "timed out waiting for the host hello"))??
        .ok_or_else(|| {
            io::Error::new(io::ErrorKind::UnexpectedEof, "the host closed before it said hello")
        })?;
    match Message::decode(&hello) {
        Ok(Message::Hello { version }) if version == PROTOCOL_VERSION => Ok((reader, writer)),
        Ok(Message::Hello { version }) => Err(io::Error::new(
            io::ErrorKind::InvalidData,
            format!("the host speaks version {version}, this is {PROTOCOL_VERSION}"),
        )),
        Ok(other) => Err(io::Error::new(
            io::ErrorKind::InvalidData,
            format!("the host said kind {} before hello", other.kind()),
        )),
        Err(error) => Err(io::Error::new(io::ErrorKind::InvalidData, error)),
    }
}

/// A valid hello replaces the old session, including its unread input and any blocked write.
/// An incomplete or invalid hello never displaces the active host.
pub async fn serve_hosts<S, A, F, C>(accept: A, universe: Arc<Universe>, clock: C) -> io::Result<()>
where
    S: AsyncRead + AsyncWrite + Unpin,
    A: Fn() -> F,
    F: Future<Output = io::Result<S>>,
    C: Fn() -> i64 + Copy,
{
    let next_hello = || async {
        loop {
            match accept().await {
                Ok(stream) => match read_hello(stream).await {
                    Ok(link) => return link,
                    Err(error) => eprintln!("eve-sim: the host handshake ended: {error}"),
                },
                Err(error) => {
                    eprintln!("eve-sim: accept failed: {error}");
                    tokio::time::sleep(Duration::from_millis(100)).await;
                }
            }
            tokio::task::yield_now().await;
        }
    };
    let mut incoming = Box::pin(next_hello());
    let mut current = None;
    loop {
        tokio::select! {
            biased;
            link = &mut incoming => {
                current = Some(Box::pin(serve_session(link, Arc::clone(&universe), clock)));
                eprintln!("eve-sim: the host connected");
                incoming.set(next_hello());
            }
            ended = async {
                match current.as_mut() {
                    Some(session) => session.await,
                    None => pending().await,
                }
            } => {
                current = None;
                match ended {
                    Ok(()) => eprintln!("eve-sim: the host went away"),
                    Err(error) => eprintln!("eve-sim: the host connection ended: {error}"),
                }
            }
        }
    }
}

async fn serve_session<S, C>(
    (mut reader, mut writer): HostLink<S>,
    universe: Arc<Universe>,
    clock: C,
) -> io::Result<()>
where
    S: AsyncRead + AsyncWrite + Unpin,
    C: Fn() -> i64,
{
    let mut sim = Sim::new(universe);
    let mut send_buffer = Vec::new();
    let replies =
        sim.handle(Message::Hello { version: PROTOCOL_VERSION }, clock()).map_err(io::Error::other)?;
    write_all(&mut writer, &replies, &mut send_buffer).await?;
    let mut poll = tokio::time::interval(Duration::from_millis(1000 / u64::from(POLL_HZ)));
    poll.set_missed_tick_behavior(MissedTickBehavior::Skip);

    loop {
        tokio::select! {
            frame = reader.next() => {
                let Some(payload) = frame? else { return Ok(()) };
                let decoded = Message::decode(&payload);
                // The frame is complete. Activate starts with the session ID and expects a command 17 reply.
                if let Err(DecodeError::BadValue(_)) = decoded
                    && let [kind::ACTIVATE, body @ ..] = &payload[..]
                    && let Some(session) = body.first_chunk()
                {
                    let refusal = Message::Refused {
                        session_id: u64::from_le_bytes(*session),
                        command: 17,
                        reason: "UNSUPPORTED_MODULE".into(),
                    };
                    write_all(&mut writer, &[refusal], &mut send_buffer).await?;
                    tokio::task::yield_now().await;
                    continue;
                }
                let message = decoded.map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))?;
                if let Message::Hello { version } = &message {
                    return Err(io::Error::new(
                        io::ErrorKind::InvalidData,
                        format!("the host said hello again with version {version} after the handshake"),
                    ));
                }
                let (kind, started) = (message.kind(), Instant::now());
                let replies = sim.handle_with_frame_len(message, clock(), payload.len() + 4).map_err(io::Error::other)?;
                note_slow(started, || format!("handling a message of kind {kind}"));
                let started = Instant::now();
                write_all(&mut writer, &replies, &mut send_buffer).await?;
                note_slow(started, || format!("writing the replies to kind {kind}"));
            }
            _ = poll.tick() => {
                let poll_started = Instant::now();
                let due = sim.poll(clock());
                note_slow(poll_started, || "the poll".to_owned());
                let started = Instant::now();
                write_all(&mut writer, &due, &mut send_buffer).await?;
                note_slow(started, || "writing the poll's messages".to_owned());
                give_host_time_after_poll(&mut poll, poll_started);
            }
        }
        // Frames already buffered in memory must not keep the accept loop from seeing a new hello.
        tokio::task::yield_now().await;
    }
}

fn give_host_time_after_poll(poll: &mut Interval, started: Instant) {
    // Skip still leaves one overdue tick ready, which can put another slow poll ahead of waiting Host frames.
    if started.elapsed() >= poll.period() {
        poll.reset();
    }
}

/// One loop does all the work, so a step this long keeps every waiting request waiting; it is written to the log.
const SLOW_STEP: Duration = Duration::from_secs(2);

fn note_slow(started: Instant, what: impl FnOnce() -> String) {
    let took = started.elapsed();
    if took >= SLOW_STEP {
        eprintln!("eve-sim: {} took {:.1} s", what(), took.as_secs_f64());
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn successive_crowded_writes_reuse_storage_without_replaying_a_previous_frame() {
        let mut buffer = Vec::new();
        let mut output = Vec::new();
        for count in [2, 2048] {
            let messages: Vec<_> = (1..=count)
                .map(|session_id| Message::Notify {
                    session_id,
                    name: "DoDestinyUpdate".into(),
                    id_type: "clientID".into(),
                    args: vec![0; 256].into(),
                })
                .collect();
            let expected: Vec<_> = messages.iter().flat_map(Message::encode).collect();
            write_all(&mut output, &messages, &mut buffer).await.unwrap();
            assert_eq!(output, expected);
            let allocation = buffer.as_ptr();
            output.clear();
            write_all(&mut output, &[], &mut buffer).await.unwrap();
            assert!(output.is_empty());
            write_all(&mut output, &messages, &mut buffer).await.unwrap();
            assert_eq!(allocation, buffer.as_ptr());
            assert_eq!(output, expected);
            output.clear();
        }
    }

    #[tokio::test]
    async fn large_notifications_borrow_their_arguments_through_partial_host_writes() {
        use std::io::IoSlice;
        use std::pin::Pin;
        use std::task::{Context, Poll};

        struct ShortWriter<'a> {
            expected: [&'a [u8]; 2],
            borrowed: [bool; 2],
            output: Vec<u8>,
        }

        impl AsyncWrite for ShortWriter<'_> {
            fn poll_write(
                mut self: Pin<&mut Self>,
                _: &mut Context<'_>,
                bytes: &[u8],
            ) -> Poll<io::Result<usize>> {
                let count = bytes.len().min(32 * 1024);
                self.output.extend_from_slice(&bytes[..count]);
                Poll::Ready(Ok(count))
            }

            fn poll_write_vectored(
                mut self: Pin<&mut Self>,
                _: &mut Context<'_>,
                slices: &[IoSlice<'_>],
            ) -> Poll<io::Result<usize>> {
                for index in 0..self.expected.len() {
                    let expected = self.expected[index];
                    self.borrowed[index] |= slices.iter().any(|slice| {
                        slice.len() == expected.len() && std::ptr::eq(slice.as_ptr(), expected.as_ptr())
                    });
                }
                let mut remaining = 32 * 1024;
                for slice in slices {
                    let count = slice.len().min(remaining);
                    self.output.extend_from_slice(&slice[..count]);
                    remaining -= count;
                }
                Poll::Ready(Ok(32 * 1024 - remaining))
            }

            fn is_write_vectored(&self) -> bool {
                true
            }

            fn poll_flush(self: Pin<&mut Self>, _: &mut Context<'_>) -> Poll<io::Result<()>> {
                Poll::Ready(Ok(()))
            }

            fn poll_shutdown(self: Pin<&mut Self>, _: &mut Context<'_>) -> Poll<io::Result<()>> {
                Poll::Ready(Ok(()))
            }
        }

        let small = Message::HelloAck { version: PROTOCOL_VERSION, poll_hz: POLL_HZ };
        let messages = [
            Message::Notify {
                session_id: 1,
                name: "DoDestinyUpdate".into(),
                id_type: "clientID".into(),
                args: vec![0x55; 384 * 1024].into(),
            },
            small.clone(),
            Message::ServiceNotify {
                session_id: 2,
                service: "target".into(),
                method: "FailLockTarget".into(),
                args: vec![0x33; 288 * 1024],
            },
            small,
        ];
        let Message::Notify { args: first, .. } = &messages[0] else { unreachable!() };
        let Message::ServiceNotify { args: second, .. } = &messages[2] else { unreachable!() };
        let mut writer = ShortWriter { expected: [first, second], borrowed: [false; 2], output: Vec::new() };
        let mut batch = Vec::new();
        write_all(&mut writer, &messages, &mut batch).await.unwrap();

        let expected: Vec<_> = messages.iter().flat_map(Message::encode).collect();
        assert_eq!(writer.output, expected);
        assert_eq!(writer.borrowed, [true; 2]);
        assert!(batch.capacity() < first.len().min(second.len()));
    }

    #[test]
    #[ignore = "timed frame-encoding workload"]
    fn notification_frame_append_profile() {
        use std::hint::black_box;

        let messages: Vec<_> = (1..=512)
            .map(|session_id| Message::Notify {
                session_id,
                name: "DoDestinyUpdate".into(),
                id_type: "clientID".into(),
                args: vec![0; 256].into(),
            })
            .collect();
        let old_encode = |message: &Message, batch: &mut Vec<u8>| {
            let payload = message.payload();
            batch.extend_from_slice(&(payload.len() as u32).to_le_bytes());
            batch.extend_from_slice(&payload);
        };
        let (mut materialized, mut direct) = (Vec::new(), Vec::new());
        for (encode, batch) in [
            (old_encode as fn(&Message, &mut Vec<u8>), &mut materialized),
            (Message::encode_into, &mut direct),
        ] {
            for message in &messages {
                encode(message, batch);
            }
        }
        assert_eq!(materialized, direct);

        let measure = |batch: &mut Vec<u8>, encode: fn(&Message, &mut Vec<u8>)| {
            let start = Instant::now();
            for _ in 0..1_000 {
                batch.clear();
                for message in black_box(&messages) {
                    encode(message, batch);
                }
                black_box(&batch);
            }
            start.elapsed()
        };
        eprintln!(
            "1,000 batches of 512 notifications: materialized {:?}, direct {:?}",
            measure(&mut materialized, old_encode),
            measure(&mut direct, Message::encode_into),
        );
    }

    #[tokio::test]
    async fn an_oversized_ballpark_snapshot_is_fragmented_before_the_following_message() {
        const NAME: &str = "DoDestinyUpdate";
        const ID_TYPE: &str = "clientID";
        const OVERHEAD: usize = 1 + 8 + 2 + NAME.len() + 2 + ID_TYPE.len() + 4;
        let next = Message::HelloAck { version: PROTOCOL_VERSION, poll_hz: 4 };
        for size in [MAX_FRAME - 1, MAX_FRAME, MAX_FRAME + 1, 2 * MAX_FRAME, 3 * MAX_FRAME + 13] {
            let snapshot = Message::Notify {
                session_id: 7,
                name: NAME.into(),
                id_type: ID_TYPE.into(),
                args: (0..size - OVERHEAD).map(|index| (index % 251) as u8).collect::<Vec<_>>().into(),
            };
            let previous = next.encode();
            let original = snapshot.encode();
            let expected: Vec<u8> = previous
                .iter()
                .copied()
                .chain(original[4..].chunks(MAX_FRAME).enumerate().flat_map(|(index, chunk)| {
                    let more = if (index + 1) * MAX_FRAME < size { MORE_FRAGMENTS } else { 0 };
                    ((chunk.len() as u32) | more).to_le_bytes().into_iter().chain(chunk.iter().copied())
                }))
                .chain(previous.iter().copied())
                .collect();
            let mut output = Vec::new();
            write_all(&mut output, &[next.clone(), snapshot.clone(), next.clone()], &mut Vec::new())
                .await
                .unwrap();
            assert_eq!(output, expected);
            let mut cursor = previous.len();
            let mut assembled = Vec::new();
            loop {
                let header = u32::from_le_bytes(output[cursor..cursor + 4].try_into().unwrap());
                let len = (header & !MORE_FRAGMENTS) as usize;
                cursor += 4;
                assembled.extend_from_slice(&output[cursor..cursor + len]);
                cursor += len;
                if header & MORE_FRAGMENTS == 0 {
                    break;
                }
            }
            assert_eq!(Message::decode(&assembled).unwrap(), snapshot);
            assert_eq!(&output[cursor..], previous);
        }
    }

    #[tokio::test(start_paused = true)]
    async fn an_overrun_leaves_time_for_a_waiting_host_frame() {
        let period = Duration::from_millis(1000 / u64::from(POLL_HZ));
        let mut poll = tokio::time::interval(period);
        poll.set_missed_tick_behavior(MissedTickBehavior::Skip);
        poll.tick().await;
        let started = Instant::now();
        tokio::time::advance(period * 3).await;

        give_host_time_after_poll(&mut poll, started);

        let (mut host, reader) = tokio::io::duplex(16);
        let mut frames = FrameReader::new(reader, MAX_FRAME);
        host.write_all(&[1, 0, 0, 0, 42]).await.unwrap();
        tokio::select! {
            biased;
            _ = poll.tick() => panic!("an overdue poll ran before a queued host frame"),
            frame = frames.next() => assert_eq!(frame.unwrap().unwrap().as_ref(), &[42]),
        }
    }

    #[tokio::test]
    async fn a_partial_sim_frame_survives_select_cancellation() {
        use tokio::io::AsyncWriteExt;

        let (mut writer, reader) = tokio::io::duplex(16);
        let mut frames = FrameReader::new(reader, MAX_FRAME);

        writer.write_all(&[3, 0]).await.unwrap();
        tokio::select! {
            frame = frames.next() => panic!("partial header unexpectedly produced {frame:?}"),
            _ = tokio::time::sleep(Duration::from_millis(10)) => {}
        }

        writer.write_all(&[0, 0, 1]).await.unwrap();
        tokio::select! {
            frame = frames.next() => panic!("partial payload unexpectedly produced {frame:?}"),
            _ = tokio::time::sleep(Duration::from_millis(10)) => {}
        }

        writer.write_all(&[2, 3]).await.unwrap();
        assert_eq!(frames.next().await.unwrap().unwrap().as_ref(), &[1, 2, 3]);
    }
}
