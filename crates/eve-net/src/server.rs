//! The client-facing server: accepts TCP connections, runs the handshake, then relays packets between
//! the client and the host until either side goes away.

use std::future::Future;
use std::io::{self, IoSlice};
use std::net::SocketAddr;
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use bytes::{Bytes, BytesMut};
use tokio::io::{AsyncWrite, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::{Notify, OwnedSemaphorePermit, Semaphore, watch};
use tokio::task::JoinSet;

use crate::frame::{FrameReader, MAX_FRAME, put_frame, write_all_vectored};
use crate::handshake::{self, Environment, HandshakeError, SessionIds};
use crate::host::{ClientOut, HostLink, client_queue};

const MAX_PENDING_HANDSHAKES: usize = 256;
/// How long a cut-off client's input is still read, so that closing does not reset the connection.
const CLOSE_LINGER: Duration = Duration::from_secs(5);

#[derive(Debug, Clone)]
pub struct ServeConfig {
    /// The node id clients are told they are connected to.
    pub node_id: u32,
    /// How long a client has to complete the handshake.
    pub handshake_timeout: Duration,
    /// How long it has instead once its queue check is answered: the client logs in on the
    /// connection its login screen opened, whenever the player presses Connect.
    pub login_screen_timeout: Duration,
}

impl Default for ServeConfig {
    fn default() -> Self {
        Self {
            node_id: crate::profile::PROXY_NODE_ID,
            handshake_timeout: Duration::from_secs(30),
            login_screen_timeout: Duration::from_secs(15 * 60),
        }
    }
}

fn reserve_pending_handshake(pending: &Arc<Semaphore>) -> Option<OwnedSemaphorePermit> {
    pending.clone().try_acquire_owned().ok()
}

fn now_ms() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |elapsed| elapsed.as_millis() as u64)
}

/// Serves clients until `shutdown` resolves or the link to the host goes down.
pub async fn serve(
    listener: TcpListener,
    link: Arc<HostLink>,
    config: ServeConfig,
    shutdown: impl Future<Output = ()>,
) -> io::Result<()> {
    let config = Arc::new(config);
    let deliver_windows = !matches!(std::env::var("EVE_MOD_RENDERER").as_deref(), Ok("0" | "false" | "off"));
    let signed_func = handshake::signed_func(deliver_windows);
    let session_ids = Arc::new(SessionIds::default());
    let pending_handshakes = Arc::new(Semaphore::new(MAX_PENDING_HANDSHAKES));
    let (stop_handshakes, stopping) = watch::channel(false);
    let mut connections = JoinSet::new();
    tokio::pin!(shutdown);
    let result = loop {
        tokio::select! {
            accepted = listener.accept() => {
                match accepted {
                    Ok((stream, peer)) => {
                        if let Some(permit) = reserve_pending_handshake(&pending_handshakes) {
                            connections.spawn(connection(stream, peer, link.clone(), config.clone(), signed_func.clone(), session_ids.clone(), (permit, stopping.clone())));
                        }
                    }
                    Err(error) => break Err(error),
                }
            }
            Some(_) = connections.join_next(), if !connections.is_empty() => {}
            () = &mut shutdown => break Ok(()),
            () = link.closed() => break Err(io::Error::new(io::ErrorKind::ConnectionAborted, "the link to the host closed")),
        }
    };
    drop(listener);
    stop_handshakes.send_replace(true);
    tokio::select! {
        () = drain_connections(&mut connections) => {}
        () = link.closed() => {
            if tokio::time::timeout(CLOSE_LINGER, drain_connections(&mut connections)).await.is_err() {
                connections.abort_all();
                drain_connections(&mut connections).await;
            }
        }
    }
    result
}

async fn drain_connections(connections: &mut JoinSet<()>) {
    while connections.join_next().await.is_some() {}
}

async fn connection(
    stream: TcpStream,
    peer: SocketAddr,
    link: Arc<HostLink>,
    config: Arc<ServeConfig>,
    signed_func: Bytes,
    session_ids: Arc<SessionIds>,
    handshake: (OwnedSemaphorePermit, watch::Receiver<bool>),
) {
    let (handshake_permit, mut stopping) = handshake;
    let _ = stream.set_nodelay(true);
    let (read, mut write) = stream.into_split();
    let mut reader = FrameReader::new(read, MAX_FRAME);

    let environment = Environment {
        node_id: config.node_id,
        user_count: link.user_count(),
        config_vals: link.cluster_config(),
        signed_func,
        session_ids,
    };
    let address = peer.ip().to_string();
    let mut limit = config.handshake_timeout;
    let outcome = {
        let queue_checked = Notify::new();
        let attempt = handshake::perform_noting_queue_check(
            &mut reader,
            &mut write,
            &*link,
            &environment,
            &address,
            now_ms(),
            &queue_checked,
        );
        tokio::pin!(attempt);
        tokio::select! {
            _ = stopping.changed() => return,
            () = link.closed() => return,
            outcome = &mut attempt => Ok(outcome),
            () = tokio::time::sleep(limit) => Err(()),
            () = queue_checked.notified() => {
                limit = config.login_screen_timeout;
                tokio::select! {
                    _ = stopping.changed() => return,
                    () = link.closed() => return,
                    outcome = tokio::time::timeout(limit, &mut attempt) => outcome.map_err(|_| ()),
                }
            }
        }
    };
    let login = match outcome {
        Ok(Ok(login)) => login,
        Ok(Err(HandshakeError::Closed)) => return,
        Ok(Err(error)) => {
            eprintln!("eve-net: {peer}: {error}");
            return;
        }
        Err(_) => {
            eprintln!("eve-net: {peer}: the handshake did not finish in {limit:?}");
            return;
        }
    };

    drop(handshake_permit);
    let session_id = login.session_id;
    let (queue, outgoing) = client_queue();
    let (cancel, mut cancelled) = tokio::sync::watch::channel(false);
    if link.open_session(&login, queue, cancel.clone()).await.is_err() {
        return;
    }
    let mut writer = tokio::spawn(client_writer(write, outgoing));

    // Relay until the client leaves, the host cuts the client off, or the link fails.
    let relay = async {
        loop {
            match reader.next().await {
                Ok(Some(packet)) => {
                    if link.packet(session_id, packet).await.is_err() {
                        break;
                    }
                }
                Ok(None) => break,
                Err(error) => {
                    eprintln!("eve-net: {peer}: {error}");
                    break;
                }
            }
        }
    };
    let cut_off = tokio::select! {
        () = relay => false,
        _ = &mut writer => true,
        _ = cancelled.changed() => false,
    };
    drop(cancel);
    writer.abort();
    link.close_session(session_id).await;
    if cut_off {
        // Closing with unread input resets the connection, and Windows then discards the
        // close reason before the client has read it.
        let drain = async { while let Ok(Some(_)) = reader.next().await {} };
        let _ = tokio::time::timeout(CLOSE_LINGER, drain).await;
    }
}

/// Writes what the host sends for this client, batching what has piled up into one write.
pub(super) async fn client_writer<W: AsyncWrite + Unpin>(
    mut writer: W,
    mut outgoing: tokio::sync::mpsc::Receiver<ClientOut>,
) {
    const BATCH_BYTES: usize = 256 * 1024;
    let mut buffer = BytesMut::with_capacity(64 * 1024);
    while let Some(mut next) = outgoing.recv().await {
        let mut closing = None;
        loop {
            match next {
                ClientOut::Packet(payload) if payload.len() >= BATCH_BYTES => {
                    if !buffer.is_empty() && writer.write_all(&buffer).await.is_err() {
                        return;
                    }
                    buffer.clear();
                    let header = (payload.len() as u32).to_le_bytes();
                    let mut slices = [IoSlice::new(&header), IoSlice::new(&payload)];
                    if write_all_vectored(&mut writer, &mut slices).await.is_err() {
                        return;
                    }
                    break;
                }
                ClientOut::Packet(payload) => put_frame(&mut buffer, &payload),
                ClientOut::Close(reason) => {
                    closing = Some(reason);
                    break;
                }
            }
            if buffer.len() >= BATCH_BYTES {
                break;
            }
            let Ok(ready) = outgoing.try_recv() else { break };
            next = ready;
        }
        if let Some(reason) = &closing
            && let Ok(bytes) = eve_marshal::encode(&handshake::transport_closed(reason))
        {
            put_frame(&mut buffer, &bytes);
        }
        if !buffer.is_empty() && writer.write_all(&buffer).await.is_err() {
            return;
        }
        buffer.clear();
        if closing.is_some() {
            let _ = writer.shutdown().await;
            return;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{MAX_PENDING_HANDSHAKES, drain_connections, reserve_pending_handshake};
    use std::sync::Arc;
    use tokio::sync::Semaphore;

    #[tokio::test]
    async fn large_client_frames_are_borrowed_without_reordering_packets_or_close() {
        use std::io::{self, IoSlice};
        use std::pin::Pin;
        use std::task::{Context, Poll};

        use bytes::{Bytes, BytesMut};
        use tokio::io::AsyncWrite;

        use super::{ClientOut, client_queue, client_writer, handshake, put_frame};

        struct ShortWriter<'a> {
            large_packet: &'a [u8],
            borrowed: bool,
            bytes: Vec<u8>,
            closed: bool,
        }

        impl AsyncWrite for ShortWriter<'_> {
            fn poll_write(
                mut self: Pin<&mut Self>,
                _: &mut Context<'_>,
                bytes: &[u8],
            ) -> Poll<io::Result<usize>> {
                let count = bytes.len().min(32 * 1024);
                self.bytes.extend_from_slice(&bytes[..count]);
                Poll::Ready(Ok(count))
            }

            fn poll_write_vectored(
                mut self: Pin<&mut Self>,
                _: &mut Context<'_>,
                buffers: &[IoSlice<'_>],
            ) -> Poll<io::Result<usize>> {
                self.borrowed |= buffers.iter().any(|bytes| {
                    bytes.len() == self.large_packet.len()
                        && std::ptr::eq(bytes.as_ptr(), self.large_packet.as_ptr())
                });
                let mut remaining = 32 * 1024;
                for bytes in buffers {
                    let count = bytes.len().min(remaining);
                    self.bytes.extend_from_slice(&bytes[..count]);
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

            fn poll_shutdown(mut self: Pin<&mut Self>, _: &mut Context<'_>) -> Poll<io::Result<()>> {
                self.closed = true;
                Poll::Ready(Ok(()))
            }
        }

        let large = Bytes::from(vec![0x55; 384 * 1024]);
        let (send, receive) = client_queue();
        send.try_send(ClientOut::Packet(Bytes::from_static(b"before"))).unwrap();
        send.try_send(ClientOut::Packet(large.clone())).unwrap();
        send.try_send(ClientOut::Packet(Bytes::from_static(b"after"))).unwrap();
        send.try_send(ClientOut::Close("ACL_SHUTTINGDOWN".into())).unwrap();

        let mut expected = BytesMut::new();
        put_frame(&mut expected, b"before");
        put_frame(&mut expected, &large);
        put_frame(&mut expected, b"after");
        put_frame(
            &mut expected,
            &eve_marshal::encode(&handshake::transport_closed("ACL_SHUTTINGDOWN")).unwrap(),
        );
        let mut writer =
            ShortWriter { large_packet: &large, borrowed: false, bytes: Vec::new(), closed: false };

        client_writer(&mut writer, receive).await;

        assert_eq!(writer.bytes.as_slice(), &expected[..]);
        assert!(writer.closed);
        assert!(writer.borrowed, "the packet was copied into the client's batching buffer");
    }

    #[tokio::test]
    async fn shutdown_waits_for_existing_connections_to_finish() {
        let (release, waiting) = tokio::sync::oneshot::channel::<()>();
        let mut connections = tokio::task::JoinSet::new();
        connections.spawn(async move {
            let _ = waiting.await;
        });
        let draining = tokio::spawn(async move { drain_connections(&mut connections).await });
        tokio::task::yield_now().await;
        assert!(!draining.is_finished());
        release.send(()).unwrap();
        tokio::time::timeout(std::time::Duration::from_secs(2), draining).await.unwrap().unwrap();
    }

    #[test]
    fn pending_handshakes_are_capped_until_a_slot_is_released() {
        let pending = Arc::new(Semaphore::new(MAX_PENDING_HANDSHAKES));
        let permits: Vec<_> = (0..MAX_PENDING_HANDSHAKES)
            .map(|_| reserve_pending_handshake(&pending).expect("available handshake slot"))
            .collect();

        assert!(reserve_pending_handshake(&pending).is_none());
        drop(permits);
        assert!(reserve_pending_handshake(&pending).is_some());
    }
}
