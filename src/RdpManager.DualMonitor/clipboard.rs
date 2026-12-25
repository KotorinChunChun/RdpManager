use std::{
    collections::HashMap,
    fmt,
    fs::{self, File, OpenOptions},
    io::{Read, Seek, SeekFrom, Write},
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};

use anyhow::{Context, ensure};
use base64::Engine as _;
use ironrdp_cliprdr::{
    backend::{ClipboardMessage, CliprdrBackend, CliprdrBackendFactory},
    is_windows_device_name,
    pdu::{
        ClipboardFileAttributes, ClipboardFormat, ClipboardFormatId, ClipboardFormatName,
        ClipboardGeneralCapabilityFlags as Flags, FileContentsFlags, FileContentsRequest,
        FileContentsResponse, FileDescriptor, FormatDataRequest, FormatDataResponse, LockDataId,
    },
};
use ironrdp_cliprdr_format::bitmap;
use ironrdp_pdu::ironrdp_core::{IntoOwned as _, impl_as_any};
use serde::{Deserialize, Serialize};
use tokio::sync::mpsc;

const CHUNK: u32 = 256 * 1024;
const MAX_FILES: usize = 16_384;
const MAX_FILES_BYTES: u64 = 16 * 1024 * 1024 * 1024;
const LEGACY_FILE_LIMIT: u64 = 2 * 1024 * 1024 * 1024 - 1;
const MAX_IMAGE_BYTES: u64 = 32 * 1024 * 1024;
const MAX_TEXT_BYTES: u64 = 1024 * 1024;
const MAX_RELAY_REQUESTS: usize = 8;
const MAX_RELAY_CHUNK: u32 = CHUNK * 4;
// Progress may be dropped, so it must leave room for data, completion and failure notices.
const PROGRESS_RESERVE: usize = 32;
// A paste that already reads a replaced copy may finish, but an idle one loses access.
const RETIRED_IDLE: Duration = Duration::from_secs(90);

#[derive(Deserialize)]
pub(crate) struct Command {
    action: String,
    id: u32,
    #[serde(default)]
    kind: String,
    #[serde(default)]
    paths: Vec<PathBuf>,
    #[serde(default)]
    text_only: bool,
    #[serde(default)]
    delayed: bool,
    #[serde(default)]
    offer: u32,
    #[serde(default)]
    index: usize,
    #[serde(default)]
    offset: u64,
    #[serde(default)]
    count: u32,
    #[serde(default)]
    files: Vec<VirtualFile>,
    #[serde(default)]
    data: Option<String>,
}

#[derive(Debug, Serialize)]
pub(crate) struct Notice {
    kind: &'static str,
    id: u32,
    offer: u32,
    paths: Vec<PathBuf>,
    #[serde(skip_serializing_if = "Option::is_none")]
    detail: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    progress: Option<Progress>,
    #[serde(skip_serializing_if = "Option::is_none")]
    files: Option<Vec<VirtualFile>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    data: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    relay: Option<RelayRequest>,
}

#[derive(Debug, Serialize)]
struct RelayRequest {
    source: u32,
    index: usize,
    offset: u64,
    count: u32,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
struct VirtualFile {
    #[serde(default)]
    directory: bool,
    name: String,
    size: u64,
}

#[derive(Debug, Serialize)]
struct Progress {
    bytes: u64,
    total: u64,
    file: String,
    to_remote: bool,
    /// A file was read only in part. False when every started file is complete.
    pending: bool,
    locked: bool,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Representation {
    Text,
    Dib,
    DibV5,
    Files,
}

#[derive(Debug)]
enum Local {
    Text(String),
    Image(Vec<u8>),
    Files(Arc<Mutex<FileOffer>>),
}

#[derive(Debug)]
struct FileOffer {
    id: u32,
    paths: Option<Vec<PathBuf>>,
    files: Vec<VirtualFile>,
    sent: Vec<Vec<(u64, u64)>>,
    bytes: u64,
    total: u64,
    last_read: Option<Instant>,
    retired: bool,
}

impl FileOffer {
    fn being_read(&self) -> bool {
        self.last_read.is_some_and(|time| time.elapsed() < RETIRED_IDLE)
    }

    fn partly_sent(&self) -> bool {
        self.sent.iter().zip(&self.files).any(|(ranges, file)| {
            let sent: u64 = ranges.iter().map(|(start, end)| end - start).sum();
            sent != 0 && sent < file.size
        })
    }

    fn mark_sent(&mut self, index: usize, start: u64, count: u64) -> bool {
        let end = start + count;
        let mut merged = (start, end);
        let mut fresh = count;
        self.sent[index].retain(|&(left, right)| {
            if left > merged.1 || right < merged.0 {
                return true;
            }
            fresh -= end.min(right).saturating_sub(start.max(left));
            merged = (merged.0.min(left), merged.1.max(right));
            false
        });
        self.sent[index].push(merged);
        self.bytes += fresh;
        fresh != 0
    }
}

#[derive(Debug)]
struct RelayRange {
    offer: Arc<Mutex<FileOffer>>,
    request: FileContentsRequest,
    count: u32,
}

#[derive(Debug)]
struct Download {
    id: u32,
    lock: Option<u32>,
    files: Vec<FileDescriptor>,
    completed: Vec<PathBuf>,
    fetch: Option<Fetch>,
    remaining: u64,
    bytes: u64,
    total: u64,
    limit: u64,
    directory: PathBuf,
    retain: bool,
}

impl Drop for Download {
    fn drop(&mut self) {
        // Close the handle before removing an interrupted transfer on Windows.
        self.fetch = None;
        if !self.retain {
            let _ = fs::remove_dir_all(&self.directory);
        }
    }
}

#[derive(Debug)]
struct Fetch {
    request: FileContentsRequest,
    size: Option<u64>,
    output: Option<File>,
}

#[derive(Debug, Default)]
struct State {
    ready: bool,
    capabilities: Option<Flags>,
    offer: u32,
    remote: Vec<ClipboardFormat>,
    pending: Option<(u32, u32, Representation, bool)>,
    virtual_files: Option<(u32, Vec<VirtualFile>, Option<u32>)>,
    range: Option<(u32, u32, u32, u32)>,
    download: Option<Download>,
    local: Option<Local>,
    local_id: u32,
    locks: HashMap<u32, Arc<Mutex<FileOffer>>>,
    next_stream: u32,
    next_relay: u32,
    relay: HashMap<u32, RelayRange>,
}

#[derive(Clone)]
pub(crate) struct Bridge {
    root: PathBuf,
    input: Arc<dyn Fn(ClipboardMessage) -> bool + Send + Sync>,
    notices: mpsc::Sender<Notice>,
    state: Arc<Mutex<State>>,
}

impl_as_any!(Bridge);

impl fmt::Debug for Bridge {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.debug_struct("Bridge").finish_non_exhaustive()
    }
}

impl Bridge {
    pub(crate) fn new(
        root: PathBuf,
        input: impl Fn(ClipboardMessage) -> bool + Send + Sync + 'static,
        notices: mpsc::Sender<Notice>,
    ) -> Self {
        Self {
            root,
            input: Arc::new(input),
            notices,
            state: Arc::new(Mutex::new(State::default())),
        }
    }

    fn notice(&self, kind: &'static str, id: u32, offer: u32, paths: Vec<PathBuf>) {
        let _ = self.notices.try_send(Notice {
            kind,
            id,
            offer,
            paths,
            detail: None,
            progress: None,
            files: None, data: None, relay: None,
        });
    }

    fn failed(&self, kind: &'static str, id: u32, offer: u32, error: &anyhow::Error) {
        let _ = self.notices.try_send(Notice {
            kind, id, offer, paths: vec![], detail: Some(format!("{error:#}")), progress: None, files: None, data: None, relay: None,
        });
    }

    fn progress(&self, id: u32, offer: u32, progress: Progress) {
        if self.notices.capacity() <= PROGRESS_RESERVE {
            return;
        }
        let _ = self.notices.try_send(Notice {
            kind: "progress", id, offer, paths: vec![], detail: None, progress: Some(progress), files: None, data: None, relay: None,
        });
    }

    fn send(&self, message: ClipboardMessage) -> bool {
        (self.input)(message)
    }

    pub(crate) fn command(&self, command: Command) {
        let mut state = self.state.lock().expect("clipboard state");
        let id = command.id;
        let offer = state.offer;
        let outcome = match command.action.as_str() {
            "push" if state.ready => {
                match self.push(&mut state, command) {
                    Ok(()) => "sent",
                    Err(error) => {
                        self.failed("sendFailed", id, offer, &error);
                        return;
                    }
                }
            }
            "pull" if state.ready => {
                if state.pending.is_some() || state.download.is_some() {
                    "busy"
                } else if let Some((format, representation)) =
                    select_format(&state, command.text_only)
                {
                    if self.send(ClipboardMessage::SendInitiatePaste(format)) {
                        state.pending = Some((id, offer, representation, command.delayed));
                        return;
                    }
                    "receiveFailed"
                } else {
                    "noOffer"
                }
            }
            "range" if state.ready => {
                if let Err(error) = self.request_range(&mut state, &command) {
                    self.failed("rangeFailed", id, offer, &error);
                }
                return;
            }
            "relay-range" => {
                self.finish_relay(&mut state, id, command.data.as_deref());
                return;
            }
            "retire" => {
                // The local copy was replaced. A paste in progress keeps its locked data,
                // but the replaced files are no longer available to a new paste.
                if state.local_id == id {
                    state.local = None;
                    state.local_id = 0;
                }
                state.locks.retain(|_, offer| {
                    let mut offer = offer.lock().expect("clipboard file offer");
                    if offer.id != id {
                        return true;
                    }
                    offer.retired = true;
                    offer.being_read()
                });
                return;
            }
            "cancel" => {
                let matches = |offer: &Arc<Mutex<FileOffer>>| offer.lock().expect("clipboard file offer").id == id;
                if state.local_id == id {
                    state.local = None;
                    state.local_id = 0;
                }
                state.locks.retain(|_, offer| !matches(offer));
                let mut streams = Vec::new();
                state.relay.retain(|_, relay| {
                    if !matches(&relay.offer) { return true; }
                    streams.push(relay.request.stream_id);
                    false
                });
                for stream in streams {
                    let _ = self.send(ClipboardMessage::SendFileContentsResponse(FileContentsResponse::new_error(stream)));
                }
                if state.range.is_some_and(|range| range.0 == id) {
                    state.range = None;
                }
                if let Some(pending) = state.pending.as_mut().filter(|pending| pending.0 == id) {
                    // The outstanding reply has no request ID. Retain its slot until it arrives.
                    pending.0 = 0;
                }
                if state
                    .download
                    .as_ref()
                    .is_some_and(|download| download.id == id)
                {
                    state.download = None;
                }
                return;
            }
            _ => "unavailable",
        };
        self.notice(outcome, id, offer, vec![]);
    }

    fn request_range(&self, state: &mut State, command: &Command) -> anyhow::Result<()> {
        let (offer, files, lock) = state.virtual_files.as_ref().context("接続先のファイル一覧が失効しました")?;
        ensure!(*offer == command.offer && state.offer == command.offer, "接続先のコピー内容が変更されました。");
        ensure!(state.range.is_none() && state.download.is_none(), "別のファイルを取得中です。");
        let file = files.get(command.index).context("転送するファイルが見つかりません")?;
        ensure!((1..=CHUNK).contains(&command.count) && command.offset <= file.size &&
            u64::from(command.count) <= file.size - command.offset, "ファイルの読み取り範囲が無効です。");
        state.next_stream = state.next_stream.wrapping_add(1);
        let request = FileContentsRequest {
            stream_id: state.next_stream, index: command.index as i32, flags: FileContentsFlags::RANGE,
            position: command.offset, requested_size: command.count, data_id: *lock,
        };
        ensure!(self.send(ClipboardMessage::SendFileContentsRequest(request)), "転送要求を送信できません。");
        state.range = Some((command.id, *offer, state.next_stream, command.count));
        Ok(())
    }

    fn push(&self, state: &mut State, command: Command) -> anyhow::Result<()> {
        let (local, message) = match command.kind.as_str() {
            "text" => {
                let path = data_path(&self.root, &command.paths, MAX_TEXT_BYTES)?;
                let text = fs::read_to_string(path)?;
                ensure!(!text.is_empty() && !text.contains('\0'));
                (
                    Local::Text(text),
                    ClipboardMessage::SendInitiateCopy(vec![ClipboardFormat::new(
                        ClipboardFormatId::CF_UNICODETEXT,
                    )]),
                )
            }
            "image" => {
                let path = data_path(&self.root, &command.paths, MAX_IMAGE_BYTES)?;
                let image = fs::read(path)?;
                (
                    Local::Image(image),
                    ClipboardMessage::SendInitiateCopy(vec![
                        ClipboardFormat::new(ClipboardFormatId::CF_DIBV5),
                        ClipboardFormat::new(ClipboardFormatId::CF_DIB),
                    ]),
                )
            }
            "files" => {
                ensure!(
                    state
                        .capabilities
                        .is_some_and(|flags| flags.contains(Flags::STREAM_FILECLIP_ENABLED))
                );
                let mut paths = Vec::new();
                let mut metadata = Vec::new();
                for path in &command.paths { collect_tree(path, "", &mut paths, &mut metadata)?; }
                let files: Vec<_> = metadata.iter().map(descriptor).collect();
                validate_files(&files, file_limit(state))?;
                let total = metadata.iter().map(|file| file.size).sum();
                let offer = FileOffer {
                    id: command.id, paths: Some(paths), files: metadata,
                    sent: vec![vec![]; files.len()], total, bytes: 0, last_read: None, retired: false,
                };
                (
                    Local::Files(Arc::new(Mutex::new(offer))),
                    ClipboardMessage::SendInitiateFileCopy(files),
                )
            }
            "virtual" => {
                ensure!(state.capabilities.is_some_and(|flags| flags.contains(Flags::STREAM_FILECLIP_ENABLED)));
                ensure!(command.files.iter().all(|f| !f.directory || f.size == 0), "フォルダーのサイズ指定が無効です。");
                let descriptors: Vec<_> = command.files.iter().map(descriptor).collect();
                validate_files(&descriptors, file_limit(state))?;
                let total = command.files.iter().filter(|file| !file.directory).map(|file| file.size).sum();
                let sent = vec![vec![]; command.files.len()];
                let offer = FileOffer { id: command.id, paths: None, files: command.files, sent, total, bytes: 0,
                    last_read: None, retired: false };
                (Local::Files(Arc::new(Mutex::new(offer))), ClipboardMessage::SendInitiateFileCopy(descriptors))
            }
            _ => anyhow::bail!("unsupported clipboard format"),
        };
        ensure!(self.send(message));
        state.local = Some(local);
        state.local_id = command.id;
        Ok(())
    }

    fn finish_relay(&self, state: &mut State, id: u32, data: Option<&str>) {
        let Some(relay) = state.relay.remove(&id) else { return; };
        let mut offer = relay.offer.lock().expect("clipboard file offer");
        let bytes = data.and_then(|value| base64::engine::general_purpose::STANDARD.decode(value).ok());
        if let Some(bytes) = bytes.filter(|bytes| bytes.len() == relay.count as usize) {
            let response = FileContentsResponse::new_data_response(relay.request.stream_id, bytes);
            self.send_file_response(&mut offer, state.offer, &relay.request, response);
        } else {
            let _ = self.send(ClipboardMessage::SendFileContentsResponse(FileContentsResponse::new_error(relay.request.stream_id)));
            self.failed("sendFailed", offer.id, state.offer, &anyhow::anyhow!("コピー元のファイルを読み取れませんでした。"));
        }
    }

    fn send_file_response(&self, files: &mut FileOffer, offer: u32, request: &FileContentsRequest, response: FileContentsResponse<'static>) {
        let index = request.index as usize;
        let supplied = response.data().len() as u64;
        if self.send(ClipboardMessage::SendFileContentsResponse(response)) &&
            request.flags == FileContentsFlags::RANGE && supplied != 0 && files.mark_sent(index, request.position, supplied)
        {
            self.progress(files.id, offer, Progress {
                bytes: files.bytes, total: files.total, file: files.files[index].name.clone(), to_remote: true,
                pending: files.partly_sent(), locked: request.data_id.is_some(),
            });
            if files.bytes == files.total {
                self.notice("provided", files.id, offer, vec![]);
            }
        }
    }

    fn save(&self, id: u32, index: usize, name: &str, bytes: &[u8]) -> anyhow::Result<PathBuf> {
        ensure!(safe_filename(name));
        let directory = self
            .root
            .join(format!("received-{id}"))
            .join(index.to_string());
        fs::create_dir_all(&directory)?;
        let path = directory.join(name);
        OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&path)?
            .write_all(bytes)?;
        Ok(path)
    }

    fn request_file(&self, state: &mut State, mut download: Download) -> anyhow::Result<()> {
        while let Some(file) = download.files.get(download.completed.len()) {
            let index = download.completed.len();
            if is_directory(file) {
                let path = received_path(&download, file)?;
                fs::create_dir(&path)?;
                download.completed.push(path);
                continue;
            }
            state.next_stream = state.next_stream.wrapping_add(1);
            let mut fetch = Fetch {
                request: FileContentsRequest {
                    stream_id: state.next_stream,
                    index: index as i32,
                    flags: FileContentsFlags::SIZE,
                    position: 0,
                    requested_size: 8,
                    data_id: download.lock,
                },
                size: file.file_size,
                output: None,
            };
            if let Some(size) = fetch.size {
                check_file_size(size, download.limit)?;
                ensure!(size <= download.remaining, "一度に転送できる合計容量は16 GiBまでです。");
                if size == 0 {
                    let path = received_path(&download, file)?;
                    File::create_new(&path)?;
                    download.completed.push(path);
                    continue;
                }
                fetch.request_range(size);
            }
            ensure!(self.send(ClipboardMessage::SendFileContentsRequest(fetch.request.clone())), "転送要求を送信できません。");
            download.fetch = Some(fetch);
            state.download = Some(download);
            return Ok(());
        }
        download.retain = true;
        let roots = download.files.iter().zip(download.completed.iter()).filter(|(file, _)| file.relative_path.is_none())
            .map(|(_, path)| path.clone()).collect();
        self.notice("files", download.id, state.offer, roots);
        Ok(())
    }
}

impl CliprdrBackendFactory for Bridge {
    fn build_cliprdr_backend(&self) -> Box<dyn CliprdrBackend> {
        Box::new(self.clone())
    }
}

impl CliprdrBackend for Bridge {
    fn temporary_directory(&self) -> &str {
        ".cliprdr"
    }
    fn client_capabilities(&self) -> Flags {
        Flags::STREAM_FILECLIP_ENABLED | Flags::CAN_LOCK_CLIPDATA | Flags::FILECLIP_NO_FILE_PATHS
            | Flags::HUGE_FILE_SUPPORT_ENABLED
    }
    fn on_ready(&mut self) {
        self.state.lock().expect("clipboard state").ready = true;
        self.notice("ready", 0, 0, vec![]);
    }
    fn on_request_format_list(&mut self) {
        // Only advertise data explicitly supplied by the UI.
        let _ = self.send(ClipboardMessage::SendInitiateCopy(vec![]));
    }
    fn on_process_negotiated_capabilities(&mut self, capabilities: Flags) {
        self.state.lock().expect("clipboard state").capabilities = Some(capabilities);
    }
    fn on_remote_copy(&mut self, formats: &[ClipboardFormat]) {
        let mut state = self.state.lock().expect("clipboard state");
        state.offer = state.offer.wrapping_add(1);
        state.remote = formats.to_vec();
        state.virtual_files = None;
        if let Some((id, _, _, _)) = state.range.take() {
            self.failed("rangeFailed", id, state.offer, &anyhow::anyhow!("接続先のコピー内容が変更されました。"));
        }
        if let Some(download) = state.download.take() {
            self.notice("receiveFailed", download.id, state.offer, vec![]);
        }
        let kind = if formats.is_empty() { "emptyOffer" } else { "offer" };
        self.notice(kind, 0, state.offer, vec![]);
    }
    fn on_format_data_request(&mut self, request: FormatDataRequest) {
        let state = self.state.lock().expect("clipboard state");
        let response = match (request.format, &state.local) {
            (ClipboardFormatId::CF_UNICODETEXT, Some(Local::Text(text))) => {
                FormatDataResponse::new_unicode_string(text).into_owned()
            }
            (ClipboardFormatId::CF_DIBV5, Some(Local::Image(image))) => {
                bitmap::png_to_cf_dibv5(image)
                    .map(|data| FormatDataResponse::new_data(data).into_owned())
                    .unwrap_or_else(|_| FormatDataResponse::new_error())
            }
            (ClipboardFormatId::CF_DIB, Some(Local::Image(image))) => bitmap::png_to_cf_dib(image)
                .map(|data| FormatDataResponse::new_data(data).into_owned())
                .unwrap_or_else(|_| FormatDataResponse::new_error()),
            _ => FormatDataResponse::new_error(),
        };
        let _ = self.send(ClipboardMessage::SendFormatData(response));
    }
    fn on_format_data_response(&mut self, response: FormatDataResponse<'_>) {
        let mut state = self.state.lock().expect("clipboard state");
        let Some((id, offer, representation, _)) = state.pending.take() else {
            return;
        };
        if id == 0 {
            return;
        }
        let saved = match representation {
            Representation::Text
                if offer == state.offer
                    && !response.is_error()
                    && (response.data().len() as u64) <= MAX_TEXT_BYTES * 2 =>
            {
                response
                    .to_unicode_string()
                    .ok()
                    .and_then(|text| self.save(id, 0, "内容.txt", text.as_bytes()).ok())
                    .map(|path| ("text", path))
            }
            Representation::Dib | Representation::DibV5
                if offer == state.offer
                    && !response.is_error()
                    && (response.data().len() as u64) <= MAX_IMAGE_BYTES =>
            {
                let png = if representation == Representation::DibV5 {
                    bitmap::dibv5_to_png(response.data())
                } else {
                    bitmap::dib_to_png(response.data())
                };
                png.ok()
                    .filter(|data| (data.len() as u64) <= MAX_IMAGE_BYTES)
                    .and_then(|data| self.save(id, 0, "画像.png", &data).ok())
                    .map(|path| ("image", path))
            }
            _ => None,
        };
        if let Some((kind, path)) = saved {
            self.notice(kind, id, offer, vec![path]);
        } else {
            self.notice("receiveFailed", id, state.offer, vec![]);
        }
    }
    fn on_file_contents_request(&mut self, request: FileContentsRequest) {
        let mut state = self.state.lock().expect("clipboard state");
        let active = match request.data_id {
            Some(lock) => state.locks.get(&lock),
            None => match &state.local {
                Some(Local::Files(offer)) => Some(offer),
                _ => None,
            },
        }.cloned();
        let stream = request.stream_id;
        let index = request.index as usize;
        if let Some(active) = active {
            let mut offer = active.lock().expect("clipboard file offer");
            let available = !offer.retired || offer.being_read();
            if available && request.flags == FileContentsFlags::RANGE {
                offer.last_read = Some(Instant::now());
            }
            if let Some(metadata) = offer.files.get(index).filter(|_| available) {
                let size = metadata.size;
                if let Some(paths) = &offer.paths {
                    match file_response(&paths[index], size, &request) {
                        Ok(response) => {
                            self.send_file_response(&mut offer, state.offer, &request, response);
                            return;
                        }
                        Err(error) => self.failed("sendFailed", offer.id, state.offer, &error),
                    }
                } else if request.flags == FileContentsFlags::SIZE {
                    let _ = self.send(ClipboardMessage::SendFileContentsResponse(FileContentsResponse::new_size_response(stream, size)));
                    return;
                } else if request.flags == FileContentsFlags::RANGE && request.position <= size {
                    let count = u64::from(request.requested_size).min(size - request.position);
                    if count == 0 {
                        let _ = self.send(ClipboardMessage::SendFileContentsResponse(FileContentsResponse::new_data_response(stream, Vec::new())));
                        return;
                    }
                    if count <= u64::from(MAX_RELAY_CHUNK) && state.relay.len() < MAX_RELAY_REQUESTS {
                        let count = count as u32;
                        state.next_relay = state.next_relay.wrapping_add(1);
                        let id = state.next_relay;
                        let relay = RelayRequest { source: offer.id, index, offset: request.position, count };
                        if self.notices.try_send(Notice {
                            kind: "relay", id, offer: state.offer, paths: vec![], detail: None,
                            progress: None, files: None, data: None, relay: Some(relay),
                        }).is_ok() {
                            drop(offer);
                            state.relay.insert(id, RelayRange { offer: active, request, count });
                            return;
                        }
                    }
                }
            }
        }
        let _ = self.send(ClipboardMessage::SendFileContentsResponse(FileContentsResponse::new_error(stream)));
    }
    fn on_file_contents_response(&mut self, response: FileContentsResponse<'_>) {
        let mut state = self.state.lock().expect("clipboard state");
        if let Some((id, offer, stream, count)) = state.range
            && stream == response.stream_id()
        {
            state.range = None;
            let data = response.data();
            if response.is_error() || data.is_empty() || data.len() > count as usize {
                self.failed("rangeFailed", id, offer, &anyhow::anyhow!("要求した範囲を接続先から取得できませんでした。"));
            } else {
                let _ = self.notices.try_send(Notice {
                    kind: "range", id, offer, paths: vec![], detail: None, progress: None, files: None, relay: None,
                    data: Some(base64::engine::general_purpose::STANDARD.encode(data)),
                });
            }
            return;
        }
        if state.download.as_ref().and_then(|download| download.fetch.as_ref())
            .is_none_or(|fetch| fetch.request.stream_id != response.stream_id())
        {
            return;
        }
        let mut download = state.download.take().expect("clipboard file request");
        let id = download.id;
        let mut fetch = download.fetch.take().expect("clipboard file fetch");
        match fetch.write(&mut download, &response) {
            Ok(false) => {
                if self.send(ClipboardMessage::SendFileContentsRequest(fetch.request.clone())) {
                    if fetch.request.position > 0 {
                        self.progress(id, state.offer, Progress {
                            bytes: download.bytes, total: download.total,
                            file: download.files[download.completed.len()].name.clone(), to_remote: false, pending: true, locked: download.lock.is_some(),
                        });
                    }
                    download.fetch = Some(fetch);
                    state.download = Some(download);
                    return;
                }
                self.failed("receiveFailed", id, state.offer, &anyhow::anyhow!("転送要求を送信できません。"));
            }
            Ok(true) => {
                let file = &download.files[fetch.request.index as usize];
                self.progress(id, state.offer, Progress {
                    bytes: download.bytes, total: download.total, file: file.name.clone(), to_remote: false,
                    pending: download.completed.len() < download.files.len(), locked: download.lock.is_some(),
                });
                if let Err(error) = self.request_file(&mut state, download) {
                    self.failed("receiveFailed", id, state.offer, &error);
                }
            }
            Err(error) => self.failed("receiveFailed", id, state.offer, &error),
        }
    }
    fn on_remote_file_list(&mut self, files: &[FileDescriptor], lock: Option<u32>) {
        let mut state = self.state.lock().expect("clipboard state");
        let Some((id, offer, Representation::Files, delayed)) = state.pending.take() else {
            return;
        };
        if id == 0 {
            return;
        }
        let limit = file_limit(&state);
        if let Err(error) = validate_files(files, limit) {
            self.failed("receiveFailed", id, state.offer, &error);
            return;
        }
        if offer != state.offer {
            self.failed("receiveFailed", id, state.offer, &anyhow::anyhow!("接続先のクリップボードが更新されました。"));
            return;
        }
        if delayed {
            let files = files.iter().map(|file| file.file_size.or_else(|| is_directory(file).then_some(0))
                .map(|size| VirtualFile { name: relative(file), size, directory: is_directory(file) }))
                .collect::<Option<Vec<_>>>();
            if let Some(files) = files {
                let notice_files = files.clone();
                state.virtual_files = Some((offer, files, lock));
                let _ = self.notices.try_send(Notice {
                    kind: "virtual", id, offer, paths: vec![], detail: None, progress: None, relay: None,
                    files: Some(notice_files), data: None,
                });
            } else {
                self.failed("receiveFailed", id, offer, &anyhow::anyhow!(
                    "接続先がファイルの容量を提示しませんでした。「接続先から受信」を使ってください。"));
            }
            return;
        }
        if let Err(error) = self.request_file(
                &mut state,
                Download {
                    id,
                    lock,
                    files: files.to_vec(),
                    completed: vec![],
                    fetch: None,
                    remaining: MAX_FILES_BYTES,
                    total: files.iter().filter_map(|file| file.file_size).try_fold(0u64, |total, size| total.checked_add(size)).unwrap_or(u64::MAX),
                    bytes: 0,
                    limit,
                    directory: self.root.join(format!("received-{id}")),
                    retain: false,
                },
            )
        {
            self.failed("receiveFailed", id, state.offer, &error);
        }
    }
    fn on_lock(&mut self, id: LockDataId) {
        let mut state = self.state.lock().expect("clipboard state");
        if state.locks.len() < 32
            && let Some(Local::Files(paths)) = &state.local
        {
            let paths = paths.clone();
            state.locks.insert(id.0, paths);
        }
    }
    fn on_unlock(&mut self, id: LockDataId) {
        self.state
            .lock()
            .expect("clipboard state")
            .locks
            .remove(&id.0);
    }
    fn on_outgoing_locks_cleared(&mut self, ids: &[LockDataId]) {
        let mut state = self.state.lock().expect("clipboard state");
        if state
            .download
            .as_ref()
            .and_then(|download| download.lock)
            .is_some_and(|lock| ids.iter().any(|id| id.0 == lock))
            && let Some(download) = state.download.take()
        {
            self.notice("receiveFailed", download.id, state.offer, vec![]);
        }
    }
}

impl Fetch {
    fn request_range(&mut self, size: u64) {
        self.request.flags = FileContentsFlags::RANGE;
        self.request.requested_size = (size - self.request.position).min(u64::from(CHUNK)) as u32;
    }

    fn write(&mut self, download: &mut Download, response: &FileContentsResponse<'_>) -> anyhow::Result<bool> {
        ensure!(!response.is_error(), "接続先がファイルの読み取りを拒否しました（{}件目、位置 {} バイト）。",
            self.request.index + 1, self.request.position);
        let index = download.completed.len();
        let file = &download.files[index];
        let folder = download.directory.join(index.to_string());
        let partial = folder.join(".part");
        if self.size.is_none() {
            let size = response.data_as_size().context("接続先からファイルの容量を取得できません")?;
            check_file_size(size, download.limit)?;
            ensure!(size <= download.remaining, "一度に転送できる合計容量は16 GiBまでです。");
            download.total += size;
            self.size = Some(size);
            if size != 0 {
                self.request_range(size);
                return Ok(false);
            }
        }
        let size = self.size.expect("validated clipboard size");
        if self.output.is_none() {
            fs::create_dir_all(&folder).context("受信用フォルダーを作成できません")?;
            self.output = Some(OpenOptions::new().write(true).create_new(true).open(&partial)
                .context("受信用ファイルを作成できません")?);
        }
        if size != 0 {
            let bytes = response.data();
            ensure!(!bytes.is_empty() && bytes.len() <= self.request.requested_size as usize,
                "接続先から要求範囲と異なるデータを受信しました。");
            self.output.as_mut().expect("clipboard output").write_all(bytes)
                .context("受信ファイルを書き込めません。空き容量とアクセス権を確認してください")?;
            self.request.position += bytes.len() as u64;
            download.bytes += bytes.len() as u64;
            if self.request.position < size {
                self.request_range(size);
                return Ok(false);
            }
        }
        let output = self.output.take().expect("clipboard output");
        output.sync_all().context("受信ファイルを保存できません")?;
        drop(output);
        let path = received_path(download, file)?;
        ensure!(!path.try_exists()?, "受信先に同名の項目があります。");
        fs::rename(partial, &path).context("受信ファイルを確定できません")?;
        download.completed.push(path);
        download.remaining -= size;
        Ok(true)
    }
}

fn file_limit(state: &State) -> u64 {
    if state.capabilities.is_some_and(|flags| flags.contains(Flags::HUGE_FILE_SUPPORT_ENABLED)) {
        MAX_FILES_BYTES
    } else {
        LEGACY_FILE_LIMIT
    }
}

fn check_file_size(size: u64, limit: u64) -> anyhow::Result<()> {
    ensure!(size <= limit, "{}",
        if limit == LEGACY_FILE_LIMIT { "接続先と大容量転送を合意できません。1ファイルは2 GiB未満にしてください。" }
        else { "一度に転送できる容量は16 GiBまでです。" });
    Ok(())
}

fn is_directory(file: &FileDescriptor) -> bool {
    file.attributes.is_some_and(|a| a.contains(ClipboardFileAttributes::DIRECTORY))
}

fn relative(file: &FileDescriptor) -> String {
    if let Some(parent) = &file.relative_path { format!("{parent}\\{}", file.name) }
    else { file.name.clone() }
}

fn descriptor(entry: &VirtualFile) -> FileDescriptor {
    let (parent, name) = entry.name.rsplit_once('\\').unwrap_or(("", &entry.name));
    let mut file = FileDescriptor::new(name);
    // Keep an empty parent so validation rejects a rooted path instead of flattening it.
    if entry.name.contains('\\') { file = file.with_relative_path(parent); }
    if entry.directory { file.with_attributes(ClipboardFileAttributes::DIRECTORY) }
    else { file.with_attributes(ClipboardFileAttributes::NORMAL).with_file_size(entry.size) }
}

// Do not follow junctions at enumeration or when reopening a range for Explorer.
fn checked_metadata(path: &Path) -> anyhow::Result<fs::Metadata> {
    use std::os::windows::fs::MetadataExt;
    let metadata = fs::symlink_metadata(path).context("コピー元の情報を取得できません")?;
    ensure!(metadata.file_attributes() & 0x400 == 0, "リンクやジャンクションはコピーできません。");
    Ok(metadata)
}

fn collect_tree(path: &Path, parent: &str, paths: &mut Vec<PathBuf>, entries: &mut Vec<VirtualFile>) -> anyhow::Result<()> {
    ensure!(entries.len() < MAX_FILES, "フォルダーを含む項目数が上限の16384件を超えました。分けてコピーしてください。");
    let metadata = checked_metadata(path)?;
    let leaf = path.file_name().and_then(|s| s.to_str()).context("無効なファイル名です。")?;
    ensure!(safe_filename(leaf), "転送できないファイル名です。");
    let name = if parent.is_empty() { leaf.to_owned() } else { format!("{parent}\\{leaf}") };
    ensure!(name.encode_utf16().count() <= 259, "フォルダーを含む相対パスが259文字を超えました。");
    let directory = metadata.is_dir();
    ensure!(directory || metadata.is_file(), "通常のファイルまたはフォルダーを選択してください。");
    paths.push(path.to_owned());
    entries.push(VirtualFile { name: name.clone(), size: if directory { 0 } else { metadata.len() }, directory });
    if directory {
        for child in fs::read_dir(path).context("フォルダーを開けません。アクセス権を確認してください。")? {
            collect_tree(&child?.path(), &name, paths, entries)?;
        }
    }
    Ok(())
}

fn received_path(download: &Download, file: &FileDescriptor) -> anyhow::Result<PathBuf> {
    let mut path = download.directory.join("tree");
    fs::create_dir_all(&path)?;
    checked_metadata(&path)?;
    if let Some(parent) = &file.relative_path {
        for segment in parent.split('\\') {
            path.push(segment);
            ensure!(checked_metadata(&path)?.is_dir());
        }
    }
    Ok(path.join(&file.name))
}

fn validate_files(files: &[FileDescriptor], limit: u64) -> anyhow::Result<()> {
    ensure!((1..=MAX_FILES).contains(&files.len()), "フォルダーを含め16384件までです。分けてコピーしてください。");
    let mut total = 0u64;
    let mut seen = HashMap::new();
    for file in files {
        let path = relative(file);
        ensure!(safe_filename(&file.name) && path.encode_utf16().count() <= 259, "転送できないファイル名または長すぎるパスです。");
        if let Some(parent) = &file.relative_path {
            ensure!(parent.split('\\').all(safe_filename) && seen.get(&parent.to_uppercase()) == Some(&true),
                "親フォルダーの記述がないか相対パスが無効です。");
        }
        ensure!(seen.insert(path.to_uppercase(), is_directory(file)).is_none(), "同じ場所に同名の項目があります。");
        if is_directory(file) { continue; }
        if let Some(size) = file.file_size {
            check_file_size(size, limit)?;
            total = total.checked_add(size).context("受信するファイルの合計容量が大きすぎます")?;
            ensure!(total <= MAX_FILES_BYTES, "一度に転送できる合計容量は16 GiBまでです。");
        }
    }
    Ok(())
}

fn select_format(state: &State, text_only: bool) -> Option<(ClipboardFormatId, Representation)> {
    if !text_only
        && state
            .capabilities
            .is_some_and(|flags| flags.contains(Flags::STREAM_FILECLIP_ENABLED))
        && let Some(format) = state
            .remote
            .iter()
            .find(|format| format.name() == Some(&ClipboardFormatName::FILE_LIST))
    {
        return Some((format.id(), Representation::Files));
    }
    let formats = [
        (ClipboardFormatId::CF_DIBV5, Representation::DibV5),
        (ClipboardFormatId::CF_DIB, Representation::Dib),
        (ClipboardFormatId::CF_UNICODETEXT, Representation::Text),
    ];
    formats.into_iter().find(|(id, representation)| {
        (!text_only || *representation == Representation::Text)
            && state.remote.iter().any(|format| format.id() == *id)
    })
}

fn data_path<'a>(root: &Path, paths: &'a [PathBuf], limit: u64) -> anyhow::Result<&'a Path> {
    let [path] = paths else {
        anyhow::bail!("invalid clipboard input");
    };
    ensure!(path.parent() == Some(root) && fs::metadata(path)?.len() <= limit);
    Ok(path)
}

fn safe_filename(name: &str) -> bool {
    !name.is_empty()
        && name.encode_utf16().count() <= 255
        && !name.ends_with([' ', '.'])
        && !name
            .chars()
            .any(|c| c.is_control() || "/\\:<>*?\"|".contains(c))
        && !is_windows_device_name(name)
}

fn file_response(
    path: &Path,
    expected_size: u64,
    request: &FileContentsRequest,
) -> anyhow::Result<FileContentsResponse<'static>> {
    for item in path.ancestors().filter(|p| p.file_name().is_some()) { checked_metadata(item)?; }
    let mut file = File::open(path)?;
    let size = file.metadata()?.len();
    ensure!(size == expected_size, "提供したファイルの容量が変更されました。再度コピーしてください。");
    if request.flags == FileContentsFlags::SIZE {
        return Ok(FileContentsResponse::new_size_response(
            request.stream_id,
            size,
        ));
    }
    ensure!(
        request.flags == FileContentsFlags::RANGE && request.position <= size,
        "接続先がファイルの範囲外を要求しました。"
    );
    // Windows Explorer can request a full block at the end of a file. The request is
    // an upper bound; return only the remaining bytes and count those in upload progress.
    let count = u64::from(request.requested_size).min(size - request.position);
    ensure!(count <= u64::from(CHUNK) * 4, "接続先のファイル読み出し要求が分割サイズの上限を超えました。");
    file.seek(SeekFrom::Start(request.position))?;
    let mut bytes = vec![0; count as usize];
    file.read_exact(&mut bytes)?;
    Ok(FileContentsResponse::new_data_response(
        request.stream_id,
        bytes,
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn directory_list_preserves_hierarchy_and_rejects_collisions() -> anyhow::Result<()> {
        let entries = [
            VirtualFile { name: "組".into(), directory: true, size: 0 },
            VirtualFile { name: "組\\空".into(), directory: true, size: 0 },
            VirtualFile { name: "組\\zero".into(), directory: false, size: 0 },
            VirtualFile { name: "組\\空\\zero".into(), directory: false, size: 9 },
        ];
        let files: Vec<_> = entries.iter().map(descriptor).collect();
        validate_files(&files, MAX_FILES_BYTES)?;
        for (index, entry) in entries.iter().enumerate() {
            assert_eq!(entry.name, relative(&files[index]));
            assert_eq!(entry.directory, is_directory(&files[index]));
        }
        for name in ["組\\ZERO", "組\\..\\x", "組\\zero\\file", "組\\CON", "X:\\x", "\\root", "no-parent\\x"] {
            let mut invalid = files.clone();
            invalid.push(descriptor(&VirtualFile { name: name.into(), directory: false, size: 0 }));
            assert!(validate_files(&invalid, MAX_FILES_BYTES).is_err(), "{name}");
        }
        Ok(())
    }

    #[test]
    fn answers_windows_explorer_partial_final_range_and_eof() -> anyhow::Result<()> {
        let path = std::env::temp_dir().join(format!("rdpmanager-clipboard-tail-{}.bin", std::process::id()));
        let mut file = OpenOptions::new().write(true).create_new(true).open(&path)?;
        struct RemoveFixture(PathBuf);
        impl Drop for RemoveFixture {
            fn drop(&mut self) { let _ = fs::remove_file(&self.0); }
        }
        let _fixture = RemoveFixture(path.clone());
        file.write_all(b"abcdefghij")?;
        drop(file);
        let mut request = FileContentsRequest {
            stream_id: 1, index: 0, flags: FileContentsFlags::RANGE, position: 8,
            requested_size: CHUNK, data_id: None,
        };
        let reply = file_response(&path, 10, &request)?;
        assert_eq!(reply.data(), b"ij");
        request.position = 10;
        assert!(file_response(&path, 10, &request)?.data().is_empty());
        request.position = 11;
        assert!(file_response(&path, 10, &request).is_err());
        Ok(())
    }

    fn command(json: serde_json::Value) -> Command {
        serde_json::from_value(json).expect("command")
    }

    #[test]
    fn replaced_copy_finishes_active_paste_only() -> anyhow::Result<()> {
        let root = std::env::temp_dir().join(format!("rdpmanager-clipboard-retire-{}", std::process::id()));
        fs::create_dir_all(&root)?;
        struct RemoveRoot(PathBuf);
        impl Drop for RemoveRoot {
            fn drop(&mut self) { let _ = fs::remove_dir_all(&self.0); }
        }
        let _root = RemoveRoot(root.clone());
        let paths = [root.join("a.bin"), root.join("b.bin")];
        fs::write(&paths[0], b"abcdefghij")?;
        fs::write(&paths[1], b"0123456789")?;
        fs::write(root.join("text.txt"), "next")?;

        let replies = Arc::new(Mutex::new(Vec::<(bool, Vec<u8>)>::new()));
        let log = replies.clone();
        let (sender, mut notices) = mpsc::channel(64);
        let mut bridge = Bridge::new(root.clone(), move |message| {
            if let ClipboardMessage::SendFileContentsResponse(response) = message {
                log.lock().expect("log").push((response.is_error(), response.data().to_vec()));
            }
            true
        }, sender);
        bridge.on_ready();
        bridge.on_process_negotiated_capabilities(Flags::STREAM_FILECLIP_ENABLED | Flags::CAN_LOCK_CLIPDATA);
        let read = |bridge: &mut Bridge, index: i32, position: u64, count: u32, lock: Option<u32>| {
            bridge.on_file_contents_request(FileContentsRequest {
                stream_id: 1, index, flags: FileContentsFlags::RANGE, position, requested_size: count, data_id: lock,
            });
            replies.lock().expect("replies").pop().expect("reply")
        };
        let mut pending = || {
            let mut last = None;
            while let Ok(notice) = notices.try_recv() {
                last = notice.progress.map(|progress| progress.pending).or(last);
            }
            last
        };

        bridge.command(command(serde_json::json!({ "action": "push", "id": 1, "kind": "files", "paths": paths })));
        bridge.on_lock(LockDataId(7));
        assert_eq!(read(&mut bridge, 0, 0, 5, Some(7)), (false, b"abcde".to_vec()));
        assert_eq!(pending(), Some(true));

        // Replacing the local copy keeps the locked paste readable, for this copy only.
        bridge.command(command(serde_json::json!({ "action": "retire", "id": 1 })));
        assert!(read(&mut bridge, 0, 5, 5, None).0);
        bridge.command(command(serde_json::json!({ "action": "push", "id": 2, "kind": "text", "paths": [root.join("text.txt")] })));
        assert_eq!(read(&mut bridge, 0, 5, 5, Some(7)), (false, b"fghij".to_vec()));
        // One of two files is complete, so the transfer is not stalled halfway through a file.
        assert_eq!(pending(), Some(false));
        assert_eq!(read(&mut bridge, 1, 0, 10, Some(7)), (false, b"0123456789".to_vec()));
        bridge.command(command(serde_json::json!({ "action": "cancel", "id": 1 })));
        assert!(read(&mut bridge, 0, 0, 5, Some(7)).0);

        // A copy that nobody is reading is withdrawn at once.
        bridge.command(command(serde_json::json!({ "action": "push", "id": 3, "kind": "files", "paths": paths })));
        bridge.on_lock(LockDataId(8));
        bridge.command(command(serde_json::json!({ "action": "retire", "id": 3 })));
        assert!(read(&mut bridge, 0, 0, 5, Some(8)).0);
        Ok(())
    }

    #[test]
    fn progress_leaves_room_for_completion_notices() {
        let (sender, mut notices) = mpsc::channel(64);
        let bridge = Bridge::new(PathBuf::new(), |_| true, sender);
        for bytes in 0..200 {
            bridge.progress(1, 1, Progress { bytes, total: 200, file: "a.bin".into(), to_remote: true, pending: true, locked: false });
        }
        bridge.notice("provided", 1, 1, vec![]);
        let mut last = "";
        while let Ok(notice) = notices.try_recv() {
            last = notice.kind;
        }
        assert_eq!(last, "provided");
    }
}
