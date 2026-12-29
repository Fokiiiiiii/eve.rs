#![forbid(unsafe_code)]

//! One host at a time; its scenes, ships and sessions end when it disconnects or is replaced.

use std::future::{Future, pending};
use std::io;
use std::sync::Arc;
use std::time::Duration;

use eve_net::frame::FrameReader;
use eve_space::link::{DecodeError, Message, PROTOCOL_VERSION, kind};
use eve_space::sim::{POLL_HZ, Sim, Universe};
use tokio::io::{AsyncRead, AsyncWrite, AsyncWriteExt, ReadHalf, WriteHalf};
use tokio::time::{Instant, Interval, MissedTickBehavior, timeout};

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
    bytes.clear();
    for message in messages {
        let payload = message.payload();
        let mut fragments = payload.chunks(MAX_FRAME).peekable();
        while let Some(fragment) = fragments.next() {
            let more = if fragments.peek().is_some() { MORE_FRAGMENTS } else { 0 };
            bytes.extend_from_slice(&((fragment.len() as u32) | more).to_le_bytes());
            bytes.extend_from_slice(fragment);
        }
    }
    if bytes.is_empty() {
        return Ok(());
    }
    timeout(WRITE_TIMEOUT, writer.write_all(bytes))
        .await
        .map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "timed out writing to the host"))??;
    // Do not pin a one-off oversized batch for the rest of the connection.
    if bytes.capacity() > MAX_FRAME {
        *bytes = Vec::new();
    }
    Ok(())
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
    async fn an_oversized_ballpark_snapshot_is_fragmented_before_the_following_message() {
        const NAME: &str = "DoDestinyUpdate";
        const ID_TYPE: &str = "clientID";
        const OVERHEAD: usize = 1 + 8 + 2 + NAME.len() + 2 + ID_TYPE.len() + 4;
        let next = Message::HelloAck { version: PROTOCOL_VERSION, poll_hz: 4 };
        for size in [MAX_FRAME - 1, MAX_FRAME, MAX_FRAME + 1] {
            let snapshot = Message::Notify {
                session_id: 7,
                name: NAME.into(),
                id_type: ID_TYPE.into(),
                args: vec![0x4d; size - OVERHEAD].into(),
            };
            let mut output = Vec::new();
            write_all(&mut output, &[snapshot.clone(), next.clone()], &mut Vec::new()).await.unwrap();
            let first = u32::from_le_bytes(output[..4].try_into().unwrap());
            let cursor = if size > MAX_FRAME {
                assert_eq!(first, MORE_FRAGMENTS | MAX_FRAME as u32);
                let end = 4 + MAX_FRAME;
                assert_eq!(u32::from_le_bytes(output[end..end + 4].try_into().unwrap()), 1);
                let mut assembled = output[4..end].to_vec();
                assembled.push(output[end + 4]);
                assert_eq!(Message::decode(&assembled).unwrap(), snapshot);
                end + 5
            } else {
                assert_eq!(first, size as u32);
                assert_eq!(Message::decode(&output[4..4 + size]).unwrap(), snapshot);
                4 + size
            };
            assert_eq!(&output[cursor..], next.encode());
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
