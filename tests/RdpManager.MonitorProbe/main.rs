use std::io::{self, BufRead, BufWriter, Write};
use std::num::{NonZeroU16, NonZeroUsize};
use std::path::PathBuf;
use std::sync::{Arc, OnceLock};
use std::sync::atomic::{AtomicU32, Ordering};

use anyhow::{Context as _, ensure};
use ironrdp_client::config::{ConfigBuilder, Destination};
use ironrdp_client::output_channel::output_channel;
use ironrdp_client::rdp::{RdpClient, RdpInputEvent, RdpInputSender, RdpOutputEvent};
use ironrdp_input::{Database, MouseButton, MousePosition, Operation};
use ironrdp_pdu::gcc::{ClientMonitorData, Monitor, MonitorFlags};
use ironrdp_pdu::rdp::capability_sets::MajorPlatformType;
use ironrdp_pdu::rdp::server_error_info::{ErrorInfo, ProtocolIndependentCode};
use ironrdp_rdpsnd::{
    pdu::{AudioFormat, WaveFormat},
    server::{NegotiatedFormat, RdpsndError, RdpsndServerHandler},
};
use ironrdp_server::{
    BitmapUpdate, ConnectionHandler, ConnectionInfo, DesktopSize, DisplayContext, DisplayUpdate,
    KeyboardEvent, MouseEvent, PixelFormat, RdpServer, RdpServerDisplay, RdpServerDisplayUpdates,
    RdpServerInputHandler, RdpsndServerMessage, ServerEvent, ServerEventSender, ServerResult,
    SoundServerFactory,
};
use sha2::{Digest, Sha256};
use std::time::Duration;
use tokio::net::TcpListener;
use tokio::sync::mpsc;
use tokio_rustls::rustls::{self, pki_types::PrivatePkcs8KeyDer};

mod clipboard;

struct ClipboardFixture {
    bridge: clipboard::Bridge,
    events: Arc<OnceLock<mpsc::UnboundedSender<ServerEvent>>>,
}

impl ironrdp_cliprdr::backend::CliprdrBackendFactory for ClipboardFixture {
    fn build_cliprdr_backend(&self) -> Box<dyn ironrdp_cliprdr::backend::CliprdrBackend> {
        Box::new(self.bridge.clone())
    }
}

impl ServerEventSender for ClipboardFixture {
    fn set_sender(&mut self, sender: mpsc::UnboundedSender<ServerEvent>) {
        let _ = self.events.set(sender);
    }
}

impl ironrdp_server::CliprdrServerFactory for ClipboardFixture {}

const MONITOR_WIDTH: u16 = 800;
const HEIGHT: u16 = 600;
const WIDTH: u16 = MONITOR_WIDTH * 2;
const LEFT: [u8; 4] = [0x70, 0x68, 0x14, 0];
const RIGHT: [u8; 4] = [0x7b, 0x36, 0x92, 0];

#[derive(Debug, Default)]
struct FixtureSound(Option<mpsc::UnboundedSender<ServerEvent>>);

impl ServerEventSender for FixtureSound {
    fn set_sender(&mut self, sender: mpsc::UnboundedSender<ServerEvent>) {
        self.0 = Some(sender);
    }
}

impl SoundServerFactory for FixtureSound {
    fn build_backend(&self) -> Box<dyn RdpsndServerHandler> {
        Box::new(FixtureSoundStream {
            sender: self.0.clone().unwrap(),
            task: None,
        })
    }
}

#[derive(Debug)]
struct FixtureSoundStream {
    sender: mpsc::UnboundedSender<ServerEvent>,
    task: Option<tokio::task::JoinHandle<()>>,
}

const TEST_PCM: AudioFormat = AudioFormat {
    format: WaveFormat::PCM,
    n_channels: 2,
    n_samples_per_sec: 48_000,
    n_avg_bytes_per_sec: 192_000,
    n_block_align: 4,
    bits_per_sample: 16,
    data: None,
};

impl RdpsndServerHandler for FixtureSoundStream {
    fn get_formats(&self) -> &[AudioFormat] {
        std::slice::from_ref(&TEST_PCM)
    }

    fn choose_format<'a>(
        &mut self,
        formats: &'a [NegotiatedFormat],
    ) -> Option<&'a NegotiatedFormat> {
        formats.first()
    }

    fn start(&mut self, _format: &NegotiatedFormat) -> Result<(), Box<dyn RdpsndError>> {
        let sender = self.sender.clone();
        self.task = Some(tokio::spawn(async move {
            let mut timer = tokio::time::interval(Duration::from_millis(50));
            let mut time = 0;
            while !sender.is_closed() {
                timer.tick().await;
                let samples = [0x34, 0x12, 0x78, 0x56].repeat(2400);
                if sender
                    .send(ServerEvent::Rdpsnd(RdpsndServerMessage::Wave(
                        samples, time,
                    )))
                    .is_err()
                {
                    break;
                }
                time = time.wrapping_add(50);
            }
        }));
        Ok(())
    }

    fn stop(&mut self) {
        if let Some(task) = self.task.take() {
            task.abort();
        }
    }
}

impl Drop for FixtureSoundStream {
    fn drop(&mut self) {
        self.stop();
    }
}

fn monitor_layout() -> Vec<Monitor> {
    [0, MONITOR_WIDTH]
        .into_iter()
        .map(|x| Monitor {
            left: i32::from(x),
            top: 0,
            right: i32::from(x + MONITOR_WIDTH - 1),
            bottom: i32::from(HEIGHT - 1),
            flags: if x == 0 {
                MonitorFlags::PRIMARY
            } else {
                MonitorFlags::empty()
            },
        })
        .collect()
}

struct Fixture {
    connections: Arc<AtomicU32>,
    clicks: mpsc::UnboundedSender<(u16, u16)>,
    layout: Vec<Monitor>,
    report_keys: bool,
}

impl ConnectionHandler for Fixture {
    fn on_connection_info(&mut self, info: &ConnectionInfo) {
        if self.layout.len() == 1 {
            assert!(
                info.client_monitors.is_empty(),
                "single-screen desktop must omit Client Monitor Data"
            );
        } else {
            assert_eq!(
                info.client_monitors, self.layout,
                "received Client Monitor Data"
            );
        }
        self.connections.fetch_add(1, Ordering::SeqCst);
    }
}

impl RdpServerInputHandler for Fixture {
    fn keyboard(&mut self, event: KeyboardEvent) {
        if self.report_keys {
            match event {
                KeyboardEvent::Pressed { code, extended } => eprintln!("KEY down {code:02x} {extended}"),
                KeyboardEvent::Released { code, extended } => eprintln!("KEY up {code:02x} {extended}"),
                _ => (),
            }
        }
    }

    fn mouse(&mut self, event: MouseEvent) {
        if let MouseEvent::Button {
            x,
            y,
            pressed: true,
            ..
        } = event
        {
            let _ = self.clicks.send((x, y));
        }
    }
}

struct FixtureDisplay(Vec<Monitor>, Arc<tokio::sync::Notify>);

struct FixtureUpdates(std::vec::IntoIter<DisplayUpdate>, Arc<tokio::sync::Notify>);

#[async_trait::async_trait]
impl RdpServerDisplay for FixtureDisplay {
    async fn size(&mut self) -> DesktopSize {
        let left = self.0.iter().map(|monitor| monitor.left).min().unwrap();
        DesktopSize {
            width: u16::try_from(
                self.0.iter().map(|monitor| monitor.right).max().unwrap() - left + 1,
            )
            .unwrap(),
            height: u16::try_from(self.0.iter().map(|monitor| monitor.bottom).max().unwrap() + 1)
                .unwrap(),
        }
    }

    async fn updates(
        &mut self,
        _context: DisplayContext,
    ) -> ServerResult<Box<dyn RdpServerDisplayUpdates>> {
        let left = self.0.iter().map(|monitor| monitor.left).min().unwrap();
        let updates = self
            .0
            .iter()
            .zip([LEFT, RIGHT].into_iter().cycle())
            .map(|(monitor, pixel)| {
                let width = u16::try_from(monitor.right - monitor.left + 1).unwrap();
                let height = u16::try_from(monitor.bottom - monitor.top + 1).unwrap();
                DisplayUpdate::Bitmap(BitmapUpdate {
                    x: u16::try_from(monitor.left - left).unwrap(),
                    y: u16::try_from(monitor.top).unwrap(),
                    width: NonZeroU16::new(width).unwrap(),
                    height: NonZeroU16::new(height).unwrap(),
                    format: PixelFormat::BgrX32,
                    data: pixel
                        .repeat(usize::from(width) * usize::from(height))
                        .into(),
                    stride: NonZeroUsize::new(usize::from(width) * pixel.len()).unwrap(),
                })
            })
            .collect::<Vec<_>>();
        Ok(Box::new(FixtureUpdates(updates.into_iter(), self.1.clone())))
    }
}

#[async_trait::async_trait]
impl RdpServerDisplayUpdates for FixtureUpdates {
    async fn next_update(&mut self) -> ServerResult<Option<DisplayUpdate>> {
        if let Some(update) = self.0.next() {
            return Ok(Some(update));
        }
        // Only the tools fixture signals this. A fresh reply distinguishes
        // a working transport after window recovery from a cached frame.
        self.1.notified().await;
        Ok(Some(DisplayUpdate::Bitmap(BitmapUpdate {
            x: 0,
            y: 0,
            width: NonZeroU16::new(32).unwrap(),
            height: NonZeroU16::new(32).unwrap(),
            format: PixelFormat::BgrX32,
            data: [0x38, 0xb9, 0xee, 0].repeat(32 * 32).into(),
            stride: NonZeroUsize::new(32 * 4).unwrap(),
        })))
    }
}

fn read_clicks(sender: RdpInputSender) -> anyhow::Result<()> {
    let mut input = Database::new();
    for line in io::stdin().lock().lines() {
        let line = line?;
        let Some((x, y)) = line.split_once(' ') else {
            break;
        };
        let (x, y) = (x.parse::<u16>()?, y.parse::<u16>()?);
        ensure!(x < WIDTH && y < HEIGHT, "input outside desktop");
        let events = input.apply([
            Operation::MouseMove(MousePosition { x, y }),
            Operation::MouseButtonPressed(MouseButton::Left),
            Operation::MouseButtonReleased(MouseButton::Left),
        ]);
        sender
            .try_send(RdpInputEvent::FastPath(events))
            .map_err(|error| anyhow::anyhow!("{error}"))?;
    }
    sender.request_graceful_close();
    Ok(())
}

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    let mode = std::env::args().nth(1);
    tokio::task::LocalSet::new()
        .run_until(run_probe(mode.as_deref()))
        .await
}

async fn run_probe(mode: Option<&str>) -> anyhow::Result<()> {
    let recover = mode == Some("--serve-recover");
    let reboot = mode == Some("--serve-reboot");
    let clipboard_mode = matches!(mode, Some("--serve-clipboard-single" | "--serve-clipboard-dual"));
    let fixture_only = recover || reboot || clipboard_mode
        || matches!(
            mode,
            Some(
                "--serve"
                    | "--serve-mixed"
                    | "--serve-tools"
                    | "--serve-tools-single"
                    | "--serve-mixed-audio"
                    | "--serve-single"
                    | "--serve-four"
                    | "--serve-fifteen"
                    | "--serve-sixteen"
            )
        );
    let identity = rcgen::generate_simple_self_signed(vec!["127.0.0.1".into()])?;
    let certificate = identity.cert.der().clone();
    let key = PrivatePkcs8KeyDer::from(identity.signing_key.serialize_der());
    let tls = rustls::ServerConfig::builder_with_provider(Arc::new(
        rustls::crypto::aws_lc_rs::default_provider(),
    ))
    .with_safe_default_protocol_versions()?
    .with_no_client_auth()
    .with_single_cert(vec![certificate.clone()], key.into())?;

    let listener = TcpListener::bind(("127.0.0.1", 0)).await?;
    let address = listener.local_addr()?;
    let (clicks, mut click_events) = mpsc::unbounded_channel();
    let connections = Arc::new(AtomicU32::new(0));
    let mut layout = monitor_layout();
    match mode {
        Some("--serve-mixed" | "--serve-tools" | "--serve-mixed-audio") => {
            layout[1] = Monitor {
                left: -640,
                top: 0,
                right: -1,
                bottom: 799,
                flags: MonitorFlags::empty(),
            }
        }
        Some("--serve-single" | "--serve-tools-single" | "--serve-clipboard-single") => layout.truncate(1),
        Some("--serve-fifteen" | "--serve-sixteen") => {
            let count = if mode == Some("--serve-fifteen") { 15 } else { 16 };
            layout = (0..count).map(|index| {
                let left = index % 4 * 640;
                let top = index / 4 * 480;
                Monitor { left, top, right: left + 639, bottom: top + 479,
                    flags: if index == 0 { MonitorFlags::PRIMARY } else { MonitorFlags::empty() } }
            }).collect();
        }
        Some("--serve-four") => layout.extend((2..4).map(|index| Monitor {
            left: index * i32::from(MONITOR_WIDTH),
            top: 0,
            right: (index + 1) * i32::from(MONITOR_WIDTH) - 1,
            bottom: i32::from(HEIGHT) - 1,
            flags: MonitorFlags::empty(),
        })),
        _ => (),
    }
    let fixture = || Fixture {
        clicks: clicks.clone(),
        connections: connections.clone(),
        layout: layout.clone(),
        report_keys: matches!(mode, Some("--serve-tools" | "--serve-tools-single")),
    };
    let acceptor = tokio_rustls::TlsAcceptor::from(Arc::new(tls));
    let builder = RdpServer::builder().with_addr(address);
    let builder = if fixture_only {
        builder.with_hybrid(acceptor, identity.signing_key.public_key_raw().to_vec())
    } else {
        builder.with_tls(acceptor)
    };
    let (clipboard_tx, mut clipboard_rx) = mpsc::channel(64);
    let clipboard = if clipboard_mode {
        let root: PathBuf = std::env::args_os().nth(2).context("clipboard fixture directory")?.into();
        let events = Arc::new(OnceLock::<mpsc::UnboundedSender<ServerEvent>>::new());
        let send = events.clone();
        let bridge = clipboard::Bridge::new(root, move |message|
            send.get().is_some_and(|sender| sender.send(ServerEvent::Clipboard(message)).is_ok()), clipboard_tx);
        let commands = bridge.clone();
        tokio::task::spawn_blocking(move || {
            for line in io::stdin().lock().lines().map_while(Result::ok) {
                if let Ok(command) = serde_json::from_str(&line) {
                    commands.command(command);
                }
            }
        });
        Some(Box::new(ClipboardFixture { bridge, events }) as Box<dyn ironrdp_server::CliprdrServerFactory>)
    } else {
        None
    };
    let repaint = Arc::new(tokio::sync::Notify::new());
    let mut server = builder
        .with_input_handler(fixture())
        .with_display_handler(FixtureDisplay(layout.clone(), repaint.clone()))
        .with_connection_handler(Some(Box::new(fixture())))
        .with_cliprdr_factory(clipboard)
        .with_sound_factory(if mode == Some("--serve-mixed-audio") {
            Some(Box::new(FixtureSound::default()))
        } else {
            None
        })
        .build();
    if fixture_only {
        server.set_credentials(Some(ironrdp_server::Credentials {
            username: "monitor-fixture".to_owned(),
            password: "fixture-test".to_owned(),
            domain: None,
        }));
    }
    if reboot {
        let disconnect = server.error_info_disconnect_handle();
        tokio::task::spawn_blocking(move || {
            let mut command = String::new();
            if io::stdin().read_line(&mut command).is_ok() && command.trim() == "reboot" {
                let _ = disconnect.disconnect(ErrorInfo::ProtocolIndependentCode(
                    ProtocolIndependentCode::ServerReboot,
                ));
            }
        });
    }
    let mut server_task = tokio::task::spawn_local(async move {
        if reboot {
            loop {
                let (stream, _) = listener.accept().await?;
                // An intentionally refused logon must leave the next reconnect possible.
                let _ = server.run_connection(stream).await;
            }
        }
        let (stream, _) = listener.accept().await?;
        if recover {
            let cut = tokio::task::spawn_blocking(|| {
                let mut command = String::new();
                io::stdin().read_line(&mut command).map(|_| command)
            });
            tokio::select! {
                result = server.run_connection(stream) => { result?; }
                command = cut => { ensure!(command??.trim() == "cut", "Unexpected fixture control"); }
            }
            let (next, _) = listener.accept().await?;
            drop(listener);
            server.run_connection(next).await?;
        } else {
            drop(listener);
            server.run_connection(stream).await?;
        }
        Ok::<_, anyhow::Error>(())
    });
    if fixture_only {
        let mut pipe = BufWriter::new(io::stdout().lock());
        write!(pipe, "{} ", address.port())?;
        for byte in Sha256::digest(&certificate) {
            write!(pipe, "{byte:02x}")?;
        }
        writeln!(pipe)?;
        pipe.flush()?;
        loop {
            tokio::select! {
                result = &mut server_task => { result??; break; }
                notice = clipboard_rx.recv(), if !clipboard_rx.is_closed() => {
                    if let Some(notice) = notice {
                        writeln!(pipe, "{}", serde_json::to_string(&notice)?)?;
                        pipe.flush()?;
                    }
                }
                coords = click_events.recv() => {
                    let Some((x, y)) = coords else { break; };
                    if mode == Some("--serve-tools") {
                        repaint.notify_one();
                    }
                    writeln!(pipe, "{x} {y}")?;
                    pipe.flush()?;
                }
            }
        }
        return Ok(());
    }

    let config = ConfigBuilder::new()
        .with_destination(Destination::new(address.to_string())?)
        .with_username("monitor-fixture")
        .with_password("")
        .with_client_build(1)
        .with_client_dir(r"C:\")
        .with_platform(MajorPlatformType::WINDOWS)
        .with_client_name("RdpManagerProbe")
        .with_credssp(false)
        .with_desktop_width(WIDTH)
        .with_desktop_height(HEIGHT)
        .with_monitor_layout(ClientMonitorData {
            monitors: monitor_layout(),
        })
        .with_certificate_validation_callback(Arc::new(move |der, _, _| {
            der == certificate.as_ref()
        }))
        .build()?;
    let (output, mut events) = output_channel(16);
    let client = RdpClient::new(config, output);
    let input = client.input_sender();
    std::thread::spawn(move || {
        if let Err(error) = read_clicks(input) {
            eprintln!("Input: {error}");
        }
    });
    let client_task = tokio::task::spawn_local(client.run());
    let mut pipe = BufWriter::new(io::stdout().lock());
    loop {
        tokio::select! {
            event = events.recv() => match event {
                Some(RdpOutputEvent::Connected) => {
                    pipe.write_all(b"C")?;
                    pipe.write_all(&connections.load(Ordering::SeqCst).to_le_bytes())?;
                }
                Some(RdpOutputEvent::MonitorLayout(monitors)) => {
                    ensure!(monitors == monitor_layout(), "server-reported monitor layout differs");
                    pipe.write_all(b"L")?;
                    pipe.write_all(&[u8::try_from(monitors.len())?])?;
                }
                Some(RdpOutputEvent::Image { buffer, width, height }) => {
                    pipe.write_all(b"I")?;
                    pipe.write_all(&width.get().to_le_bytes())?;
                    pipe.write_all(&height.get().to_le_bytes())?;
                    pipe.write_all(bytemuck::cast_slice(&buffer))?;
                }
                Some(RdpOutputEvent::ConnectionFailure(error)) => return Err(error).context("RDP connection"),
                Some(RdpOutputEvent::Terminated(result)) => {
                    result.context("RDP termination")?;
                    break;
                }
                None => break,
                _ => {}
            },
            Some((x,y)) = click_events.recv() => {
                pipe.write_all(b"P")?;
                pipe.write_all(&x.to_le_bytes())?;
                pipe.write_all(&y.to_le_bytes())?;
            }
        }
        pipe.flush()?;
    }
    client_task.await?;
    server_task.await??;
    Ok(())
}
