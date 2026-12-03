use std::io::{self, BufWriter, Read, Write};
use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
};

use anyhow::ensure;
use ironrdp_client::{
    config::{ConfigBuilder, Destination},
    output_channel::output_channel,
    rdp::{RdpClient, RdpInputEvent, RdpInputSender, RdpOutputEvent},
};
use ironrdp_input::{Database, MouseButton, MousePosition, Operation, Scancode, WheelRotations};
use ironrdp_pdu::gcc::{ClientMonitorData, Monitor, MonitorFlags};
use ironrdp_pdu::rdp::capability_sets::MajorPlatformType;
use sha2::{Digest, Sha256};
use zeroize::Zeroizing;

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
    let mut config = ConfigBuilder::new()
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

    let (output, mut events) = output_channel(8);
    let client = RdpClient::new(config.build()?, output);
    let input = client.input_sender();
    std::thread::spawn(move || pump_input(&input, width, height));
    let task = tokio::task::spawn_local(client.run());
    let mut pipe = BufWriter::new(io::stdout().lock());
    let mut layout_confirmed = !multiple_monitors;
    while let Some(event) = events.recv().await {
        match event {
            RdpOutputEvent::MonitorLayout(monitors) if multiple_monitors => {
                if monitors.len() != layout.len()
                    || !layout.iter().all(|monitor| monitors.contains(monitor))
                {
                    pipe.write_all(b"L")?;
                    pipe.flush()?;
                    anyhow::bail!("Server did not confirm the requested monitor layout");
                }
                layout_confirmed = true;
            }
            RdpOutputEvent::Image {
                buffer,
                width: frame_width,
                height: frame_height,
            } if layout_confirmed => {
                ensure!(
                    frame_width.get() == width && frame_height.get() == height,
                    "Unexpected frame size"
                );
                pipe.write_all(b"I")?;
                pipe.write_all(bytemuck::cast_slice(&buffer))?;
            }
            RdpOutputEvent::ConnectionFailure(error) => {
                pipe.write_all(if certificate_mismatch.load(Ordering::Relaxed) {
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
                } else {
                    b"E"
                })?;
                break;
            }
            RdpOutputEvent::Terminated(result) => {
                pipe.write_all(if result.is_ok() { b"D" } else { b"E" })?;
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
        (1..=16).contains(&rectangles.len()) && rectangles[0][..2] == [0, 0],
        "Invalid primary monitor or monitor count"
    );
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

fn pump_input(input: &RdpInputSender, width: u16, height: u16) {
    let mut reader = io::stdin().lock();
    let mut state = Database::new();
    let mut message = [0; 7];
    while reader.read_exact(&mut message).is_ok() {
        let [kind, first, second, third, fourth, code, down] = message;
        let x = u16::from_le_bytes([first, second]);
        let y = u16::from_le_bytes([third, fourth]);
        let position = MousePosition {
            x: x.min(width - 1),
            y: y.min(height - 1),
        };
        let events = match kind {
            b'R' => state.release_all(),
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
                    is_vertical: true,
                    rotation_units: if down == 0 { -120 } else { 120 },
                }),
            ]),
            b'K' => {
                let scan = Scancode::from_u16(x);
                state.apply([if down == 0 {
                    Operation::KeyReleased(scan)
                } else {
                    Operation::KeyPressed(scan)
                }])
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
