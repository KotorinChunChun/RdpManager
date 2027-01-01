use std::borrow::Cow;
use std::io::{self, BufWriter, Read, Write};
use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
};

use anyhow::ensure;
use ironrdp_cfg::PropertySetExt as _;
use ironrdp_client::{
    config::{ClipboardType, ConfigBuilder, Destination},
    output_channel::output_channel,
    rdp::{RdpClient, RdpInputEvent, RdpInputSender, RdpOutputEvent},
};
use ironrdp_connector::ConnectorErrorKind;
use ironrdp_pdu::rdp::server_error_info::{ErrorInfo, ProtocolIndependentCode};
use sspi::{ErrorKind, credssp::NStatusCode};
use ironrdp_input::{Database, MouseButton, MousePosition, Operation, Scancode, WheelRotations, synchronize_event};
use ironrdp_pdu::gcc::{ClientMonitorData, KeyboardType, Monitor, MonitorFlags};
use ironrdp_pdu::input::fast_path::{FastPathInputEvent, KeyboardFlags};
use ironrdp_pdu::rdp::capability_sets::MajorPlatformType;
use ironrdp_rdpsnd::{
    client::{Rdpsnd, RdpsndClientHandler},
    pdu::{AudioFormat, AudioFormatFlags, PitchPdu, VolumePdu, WaveFormat},
};
use ironrdp_rdpsnd_native::{
    DeviceSelector,
    cpal::{PlaybackConfig, RdpsndBackend},
};
use sha2::{Digest, Sha256};
use tokio::sync::mpsc;
use zeroize::Zeroizing;

mod clipboard;

#[derive(Debug)]
enum AudioEvent {
    Ready(bool),
    Wave(Vec<u8>),
}

#[derive(Debug)]
struct RecordingAudio {
    active: Arc<AtomicBool>,
    events: mpsc::Sender<AudioEvent>,
    playback: Option<RdpsndBackend>,
}

const MAX_EMBEDDED_MONITORS: usize = 15;
const RECORDING_PCM: AudioFormat = AudioFormat {
    format: WaveFormat::PCM,
    n_channels: 2,
    n_samples_per_sec: 48_000,
    n_avg_bytes_per_sec: 192_000,
    n_block_align: 4,
    bits_per_sample: 16,
    data: None,
};

impl RdpsndClientHandler for RecordingAudio {
    fn get_flags(&self) -> AudioFormatFlags {
        AudioFormatFlags::ALIVE | self.playback.as_ref().map_or(AudioFormatFlags::empty(), |device| device.get_flags())
    }
    fn get_formats(&self) -> &[AudioFormat] {
        std::slice::from_ref(&RECORDING_PCM)
    }

    fn choose_formats(&self, offered: &[AudioFormat]) -> Vec<AudioFormat> {
        let supported = offered
            .iter()
            .any(|format| RECORDING_PCM.matches_for_negotiation(format));
        let _ = self.events.try_send(AudioEvent::Ready(supported));
        if supported {
            self.get_formats().to_vec()
        } else {
            self.playback.as_ref().map_or_else(Vec::new, |device| device.choose_formats(offered))
        }
    }

    fn wave(&mut self, format: &AudioFormat, ts: u32, data: Cow<'_, [u8]>) {
        if self.active.load(Ordering::Relaxed)
            && RECORDING_PCM.matches_for_negotiation(format)
            && data.len() <= 262_144
            && data.len() % 4 == 0
        {
            let _ = self.events.try_send(AudioEvent::Wave(data.to_vec()));
        }
        if let Some(device) = &mut self.playback {
            device.wave(format, ts, data);
        }
    }

    fn set_volume(&mut self, volume: VolumePdu) {
        if let Some(device) = &mut self.playback {
            device.set_volume(volume);
        }
    }
    fn set_pitch(&mut self, pitch: PitchPdu) {
        if let Some(device) = &mut self.playback {
            device.set_pitch(pitch);
        }
    }
    fn playback_latency(&self) -> std::time::Duration {
        self.playback.as_ref().map_or(std::time::Duration::ZERO, |device| device.playback_latency())
    }
    fn close(&mut self) {
        if let Some(device) = &mut self.playback {
            device.close();
        }
        let _ = self.events.try_send(AudioEvent::Ready(false));
    }
}

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    tokio::task::LocalSet::new().run_until(connect()).await
}

async fn connect() -> anyhow::Result<()> {
    let args = std::env::args().collect::<Vec<_>>();
    let [_, address, account, pin, monitors @ ..] = args.as_slice() else {
        anyhow::bail!("Expected target, account, server certificate and monitor layout");
    };
    ensure!(
        pin.len() == 64 && pin.is_ascii(),
        "Invalid server certificate pin"
    );
    let pin = (0..64)
        .step_by(2)
        .map(|i| u8::from_str_radix(&pin[i..i + 2], 16))
        .collect::<Result<Vec<_>, _>>()?;
    let (layout, width, height) = parse_layout(monitors)?;
    let multiple_monitors = layout.len() > 1;
    let diagnostics = std::env::var_os("RDPMANAGER_CONNECTION_DIAGNOSTICS").is_some();

    let mut password = {
        let mut pipe = io::stdin().lock();
        let mut length = [0; 4];
        pipe.read_exact(&mut length)?;
        let length = u32::from_le_bytes(length) as usize;
        ensure!((1..=2048).contains(&length), "Invalid credential length");
        let mut bytes = Zeroizing::new(vec![0; length]);
        pipe.read_exact(&mut bytes)?;
        Zeroizing::new(std::str::from_utf8(&bytes)?.to_owned())
    };
    let certificate_mismatch = Arc::new(AtomicBool::new(false));
    let pin_rejected = certificate_mismatch.clone();
    let (domain, user) = account.split_once('\\').unwrap_or(("", account.as_str()));
    let audio_active = Arc::new(AtomicBool::new(false));
    let channel_active = audio_active.clone();
    let (audio_sender, mut audio_events) = mpsc::channel(32);
    let speaker = std::env::var("RDPMANAGER_AUDIO_PLAYBACK").unwrap_or_else(|_| "none".to_owned());
    let microphone = std::env::var("RDPMANAGER_AUDIO_MICROPHONE").unwrap_or_else(|_| "none".to_owned());
    let play_on_server = speaker == "remote";
    let local_playback = (!play_on_server && speaker != "none").then(|| DeviceSelector::parse(&speaker));
    let mut properties = ironrdp_propertyset::PropertySet::new();
    properties.set_audio_mode(if play_on_server {
        ironrdp_cfg::AudioMode::PlayOnServer
    } else {
        ironrdp_cfg::AudioMode::RedirectToClient
    });
    // Use one stream for local playback and recording. The helper still redirects silent playback for recording.
    properties.insert("rdpmanager custom static audio", true);
    let mut config = ConfigBuilder::new()
        .with_property_set(&properties)?
        .with_destination(Destination::new(address)?)
        .with_username(user)
        .with_password(std::mem::take(&mut *password))
        .with_client_build(1)
        .with_client_dir(r"C:\")
        .with_platform(MajorPlatformType::WINDOWS)
        .with_client_name("RdpManager")
        .with_tls(false)
        .with_credssp(true)
        .with_desktop_width(width)
        .with_desktop_height(height)
        .with_pointer_software_rendering(false)
        .with_rdpdr(true)
        .with_audio_capture(microphone != "none")
        .with_audio_input_device((microphone != "none" && microphone != "default").then_some(microphone))
        .with_static_channel(move |_| {
            (!play_on_server).then(|| {
                let playback = local_playback.clone().map(|device| RdpsndBackend::with_config(PlaybackConfig {
                    device,
                    ..PlaybackConfig::default()
                }));
                Rdpsnd::new(Box::new(RecordingAudio {
                    active: channel_active.clone(),
                    events: audio_sender.clone(),
                    playback,
                }))
            })
        })
        .with_certificate_validation_callback(Arc::new(move |der, _, _| {
            let accepted = pin.as_slice() == &Sha256::digest(der)[..];
            pin_rejected.store(!accepted, Ordering::Relaxed);
            accepted
        }));
    if multiple_monitors {
        config = config.with_monitor_layout(ClientMonitorData {
            monitors: layout.clone(),
        });
    }
    if !domain.is_empty() {
        config = config.with_domain(domain);
    }
    // Report the local keyboard like the Windows RDP client; IronRDP otherwise reports a 101-key US keyboard.
    if let Some((keyboard_type, subtype, function_keys, layout)) =
        std::env::var("RDPMANAGER_KEYBOARD").ok().as_deref().and_then(parse_keyboard)
    {
        config = config
            .with_keyboard_type(KeyboardType::from(keyboard_type))
            .with_keyboard_subtype(subtype)
            .with_keyboard_functional_keys_count(function_keys)
            .with_keyboard_layout(layout);
    }

    let clipboard_root = std::env::var_os("RDPMANAGER_CLIPBOARD_DIRECTORY");
    config = config.with_clipboard(if clipboard_root.is_some() { ClipboardType::Enable } else { ClipboardType::Disable });
    let (output, mut events) = output_channel(8);
    let mut client = RdpClient::new(config.build()?, output);
    let input = client.input_sender();
    let (clipboard_tx, mut clipboard_events) = mpsc::channel(64);
    let clipboard = clipboard_root.map(|root| {
        let sender = input.clone();
        clipboard::Bridge::new(root.into(), move |message| sender.send_clipboard(message).is_ok(), clipboard_tx)
    });
    if let Some(bridge) = &clipboard {
        client = client.with_cliprdr_backend_factory(Box::new(bridge.clone()));
    }
    std::thread::spawn(move || pump_input(&input, width, height, &audio_active, clipboard.as_ref()));
    let task = tokio::task::spawn_local(client.run());
    let mut pipe = BufWriter::new(io::stdout().lock());
    if play_on_server {
        pipe.write_all(&[b'C', 0])?;
        pipe.flush()?;
    }
    let mut layout_confirmed = !multiple_monitors;
    let mut first_image = true;
    diag(diagnostics, "negotiation-started");
    loop {
        let event = tokio::select! {
            audio = audio_events.recv(), if !audio_events.is_closed() => {
                if let Some(audio) = audio {
                    match audio {
                        AudioEvent::Ready(ready) => pipe.write_all(&[b'C', u8::from(ready)])?,
                        AudioEvent::Wave(data) => {
                            pipe.write_all(b"A")?;
                            pipe.write_all(&(data.len() as u32).to_le_bytes())?;
                            pipe.write_all(&data)?;
                        }
                    }
                    pipe.flush()?;
                }
                continue;
            }
            notice = clipboard_events.recv(), if !clipboard_events.is_closed() => {
                if let Some(notice) = notice {
                    let bytes = serde_json::to_vec(&notice)?;
                    pipe.write_all(b"P")?;
                    pipe.write_all(&(bytes.len() as u32).to_le_bytes())?;
                    pipe.write_all(&bytes)?;
                    pipe.flush()?;
                }
                continue;
            }
            event = events.recv() => event,
        };
        let Some(event) = event else {
            break;
        };
        match event {
            RdpOutputEvent::Connected => diag(diagnostics, "activated"),
            RdpOutputEvent::LoginComplete => diag(diagnostics, "server-logon-notified"),
            RdpOutputEvent::PostLogonDisplayRedraw => diag(diagnostics, "post-logon-redraw-sent"),
            RdpOutputEvent::MonitorLayout(monitors) if multiple_monitors => {
                if diagnostics {
                    eprintln!("RDPMANAGER_STAGE monitor-layout-received {}", monitors.len());
                }
                if monitors.len() != layout.len()
                    || !layout.iter().all(|monitor| monitors.contains(monitor))
                {
                    diag(diagnostics, "monitor-layout-mismatch");
                    pipe.write_all(b"L")?;
                    pipe.flush()?;
                    anyhow::bail!("Server did not confirm the requested monitor layout");
                }
                if !layout_confirmed {
                    diag(diagnostics, "monitor-layout-matched");
                }
                layout_confirmed = true;
            }
            RdpOutputEvent::Image {
                buffer,
                width: frame_width,
                height: frame_height,
            } => {
                if first_image {
                    diag(diagnostics, "first-engine-image");
                    first_image = false;
                }
                if !layout_confirmed {
                    continue;
                }
                ensure!(
                    frame_width.get() == width && frame_height.get() == height,
                    "Unexpected frame size"
                );
                pipe.write_all(b"I")?;
                pipe.write_all(bytemuck::cast_slice(&buffer))?;
            }
            RdpOutputEvent::ConnectionFailure(error) => {
                let failure = if certificate_mismatch.load(Ordering::Relaxed) {
                    b"T"
                } else if std::error::Error::source(&error)
                    .and_then(|source| source.downcast_ref::<io::Error>())
                    .is_some_and(|cause| {
                        matches!(
                            cause.kind(),
                            io::ErrorKind::ConnectionRefused
                                | io::ErrorKind::ConnectionReset
                                | io::ErrorKind::ConnectionAborted
                                | io::ErrorKind::NotConnected
                                | io::ErrorKind::HostUnreachable
                                | io::ErrorKind::NetworkUnreachable
                                | io::ErrorKind::TimedOut
                        )
                    })
                {
                    b"N"
                } else if matches!(error.kind(), ConnectorErrorKind::Credssp(error)
                    if error.nstatus == Some(NStatusCode::ACCOUNT_LOCKED_OUT))
                {
                    b"K"
                } else if matches!(error.kind(), ConnectorErrorKind::AccessDenied)
                    || matches!(error.kind(), ConnectorErrorKind::Credssp(error)
                        if error.error_type == ErrorKind::LogonDenied
                        || matches!(error.nstatus, Some(NStatusCode::LOGON_FAILURE | NStatusCode::WRONG_PASSWORD)))
                {
                    b"Q"
                } else {
                    b"E"
                };
                diag(diagnostics, match failure[0] {
                    b'T' => "certificate-rejected",
                    b'N' => "network-failed",
                    b'K' => "account-locked",
                    b'Q' => "authentication-rejected",
                    _ => "negotiation-failed",
                });
                pipe.write_all(failure)?;
                break;
            }
            RdpOutputEvent::Terminated(result) => {
                diag(diagnostics, "session-ended");
                pipe.write_all(match result {
                    Ok(reason) if reason.description()
                        == ErrorInfo::ProtocolIndependentCode(ProtocolIndependentCode::ServerReboot).description() => b"R",
                    Ok(_) => b"D",
                    Err(_) => b"E",
                })?;
                break;
            }
            _ => {}
        }
        pipe.flush()?;
    }
    pipe.flush()?;
    task.await?;
    Ok(())
}

fn diag(enabled: bool, stage: &str) {
    if enabled {
        eprintln!("RDPMANAGER_STAGE {stage}");
    }
}

fn parse_keyboard(value: &str) -> Option<(u32, u32, u32, u32)> {
    let mut parts = value.split(',');
    let keyboard_type = parts.next()?.parse().ok()?;
    let subtype = parts.next()?.parse().ok()?;
    let function_keys = parts.next()?.parse().ok()?;
    let layout = u32::from_str_radix(parts.next()?, 16).ok()?;
    (parts.next().is_none() && (1..=8).contains(&keyboard_type) && subtype <= 0xff && (1..=24).contains(&function_keys) && layout != 0)
        .then_some((keyboard_type, subtype, function_keys, layout))
}

fn parse_layout(args: &[String]) -> anyhow::Result<(Vec<Monitor>, u16, u16)> {
    let rectangles = match args {
        [width, height] if !width.contains(',') => {
            let (width, height) = (width.parse()?, height.parse()?);
            vec![[0, 0, width, height], [width, 0, width, height]]
        }
        args => args
            .iter()
            .map(|arg| {
                let values = arg
                    .split(',')
                    .map(str::parse)
                    .collect::<Result<Vec<i32>, _>>()?;
                let [left, top, width, height] = values.as_slice() else {
                    anyhow::bail!("Invalid monitor rectangle");
                };
                Ok([*left, *top, *width, *height])
            })
            .collect::<anyhow::Result<Vec<_>>>()?,
    };
    ensure!(
        (1..=MAX_EMBEDDED_MONITORS).contains(&rectangles.len()),
        "Embedded monitor count must be between 1 and {MAX_EMBEDDED_MONITORS}"
    );
    ensure!(rectangles[0][..2] == [0, 0], "Invalid primary monitor");
    let mut monitors = Vec::with_capacity(rectangles.len());
    for (index, [left, top, width, height]) in rectangles.into_iter().enumerate() {
        ensure!(
            (-32766..=32766).contains(&left)
                && (-32766..=32766).contains(&top)
                && (200..=8192).contains(&width)
                && (200..=8192).contains(&height),
            "Invalid monitor position or size"
        );
        let monitor = Monitor {
            left,
            top,
            right: left + width - 1,
            bottom: top + height - 1,
            flags: if index == 0 {
                MonitorFlags::PRIMARY
            } else {
                MonitorFlags::empty()
            },
        };
        ensure!(
            !monitors.iter().any(|other: &Monitor| {
                other.left <= monitor.right
                    && monitor.left <= other.right
                    && other.top <= monitor.bottom
                    && monitor.top <= other.bottom
            }),
            "Overlapping monitors"
        );
        monitors.push(monitor);
    }
    let width = monitors.iter().map(|monitor| monitor.right).max().unwrap()
        - monitors.iter().map(|monitor| monitor.left).min().unwrap()
        + 1;
    let height = monitors.iter().map(|monitor| monitor.bottom).max().unwrap()
        - monitors.iter().map(|monitor| monitor.top).min().unwrap()
        + 1;
    ensure!(
        width <= 32766
            && height <= 32766
            && i64::from(width) * i64::from(height) <= 32 * 1024 * 1024,
        "Monitor layout exceeds the frame limit"
    );
    Ok((monitors, width as u16, height as u16))
}

fn pump_input(input: &RdpInputSender, width: u16, height: u16, audio: &AtomicBool, clipboard: Option<&clipboard::Bridge>) {
    let mut reader = io::stdin().lock();
    let mut state = Database::new();
    let mut message = [0; 7];
    while reader.read_exact(&mut message).is_ok() {
        let [kind, first, second, third, fourth, code, down] = message;
        let x = u16::from_le_bytes([first, second]);
        let y = u16::from_le_bytes([third, fourth]);
        if kind == b'P' {
            let length = u32::from_le_bytes([first, second, third, fourth]) as usize;
            if length == 0 || length > 2 * 1024 * 1024 { break; }
            let mut bytes = vec![0; length];
            if reader.read_exact(&mut bytes).is_err() {
                break;
            }
            if let Some(bridge) = clipboard && let Ok(command) = serde_json::from_slice(&bytes) {
                bridge.command(command);
            }
            continue;
        }
        let position = MousePosition {
            x: x.min(width - 1),
            y: y.min(height - 1),
        };
        let events = match kind {
            b'A' => {
                audio.store(down != 0, Ordering::Relaxed);
                continue;
            }
            b'R' => state.release_all(),
            b'S' => [synchronize_event(code & 1 != 0, code & 2 != 0, code & 4 != 0, code & 8 != 0)]
                .into_iter()
                .collect(),
            b'M' => state.apply([Operation::MouseMove(position)]),
            b'B' => {
                let Some(button) = MouseButton::from_web_button(code) else {
                    continue;
                };
                let operation = if down == 0 {
                    Operation::MouseButtonReleased(button)
                } else {
                    Operation::MouseButtonPressed(button)
                };
                state.apply([Operation::MouseMove(position), operation])
            }
            b'W' => state.apply([
                Operation::MouseMove(position),
                Operation::WheelRotations(WheelRotations {
                    is_vertical: code == 0,
                    rotation_units: if down == 0 { -120 } else { 120 },
                }),
            ]),
            b'K' => {
                let scan = Scancode::from_u16(x);
                if down == 0 {
                    state.apply([Operation::KeyReleased(scan)])
                } else {
                    let mut events = state.apply([Operation::KeyPressed(scan)]);
                    // IronRDP inserts a break before each repeated make. Preserve Windows
                    // autorepeat without interrupting a held key. Real breaks and focus
                    // loss still go through KeyReleased and release_all respectively.
                    events.retain(|event| {
                        !matches!(event, FastPathInputEvent::KeyboardEvent(flags, _)
                            if flags.contains(KeyboardFlags::RELEASE))
                    });
                    events
                }
            }
            _ => continue,
        };
        if !events.is_empty()
            && let Err(error) = input.try_send(RdpInputEvent::FastPath(events))
        {
            // End a stalled session instead of dropping a key or button release.
            eprintln!("Remote input could not be queued: {}", error);
            break;
        }
    }
    input.request_graceful_close();
}
