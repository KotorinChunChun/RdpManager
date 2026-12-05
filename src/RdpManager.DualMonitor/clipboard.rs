use std::{
    collections::HashMap,
    fmt,
    fs::{self, File, OpenOptions},
    io::{Read, Seek, SeekFrom, Write},
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
};

use anyhow::{Context, ensure};
use ironrdp_cliprdr::{
    backend::{ClipboardMessage, CliprdrBackend, CliprdrBackendFactory},
    chunked_fetch::{ChunkedFetch, ChunkedFetchProgress},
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
const MAX_FILES: usize = 32;
const MAX_FILES_BYTES: u64 = 256 * 1024 * 1024;
const MAX_IMAGE_BYTES: u64 = 32 * 1024 * 1024;
const MAX_TEXT_BYTES: u64 = 1024 * 1024;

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
}

#[derive(Debug, Serialize)]
pub(crate) struct Notice {
    kind: &'static str,
    id: u32,
    offer: u32,
    paths: Vec<PathBuf>,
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
    Files(Vec<PathBuf>),
}

#[derive(Debug)]
struct Download {
    id: u32,
    lock: Option<u32>,
    files: Vec<FileDescriptor>,
    completed: Vec<PathBuf>,
    fetch: Option<ChunkedFetch>,
    remaining: u64,
}

#[derive(Debug, Default)]
struct State {
    ready: bool,
    capabilities: Option<Flags>,
    offer: u32,
    remote: Vec<ClipboardFormat>,
    pending: Option<(u32, u32, Representation)>,
    download: Option<Download>,
    local: Option<Local>,
    locks: HashMap<u32, Vec<PathBuf>>,
    next_stream: u32,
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
                if self.push(&mut state, command).is_ok() {
                    "sent"
                } else {
                    "sendFailed"
                }
            }
            "pull" if state.ready => {
                if state.pending.is_some() || state.download.is_some() {
                    "busy"
                } else if let Some((format, representation)) =
                    select_format(&state, command.text_only)
                {
                    if self.send(ClipboardMessage::SendInitiatePaste(format)) {
                        state.pending = Some((id, offer, representation));
                        return;
                    }
                    "receiveFailed"
                } else {
                    "noOffer"
                }
            }
            "cancel" => {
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
                ensure!((1..=MAX_FILES).contains(&command.paths.len()));
                let mut total = 0_u64;
                let mut files = Vec::with_capacity(command.paths.len());
                for path in &command.paths {
                    let metadata = fs::metadata(path)?;
                    ensure!(metadata.is_file());
                    total = total
                        .checked_add(metadata.len())
                        .context("clipboard size")?;
                    ensure!(total <= MAX_FILES_BYTES);
                    let name = path
                        .file_name()
                        .and_then(|name| name.to_str())
                        .context("clipboard filename")?;
                    ensure!(safe_filename(name));
                    files.push(
                        FileDescriptor::new(name)
                            .with_attributes(ClipboardFileAttributes::NORMAL)
                            .with_file_size(metadata.len()),
                    );
                }
                (
                    Local::Files(command.paths),
                    ClipboardMessage::SendInitiateFileCopy(files),
                )
            }
            _ => anyhow::bail!("unsupported clipboard format"),
        };
        ensure!(self.send(message));
        state.local = Some(local);
        Ok(())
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
            if file.file_size == Some(0) {
                download
                    .completed
                    .push(self.save(download.id, index, &file.name, &[])?);
                continue;
            }

            state.next_stream = state.next_stream.wrapping_add(1);
            let stream = state.next_stream;
            let mut fetch = match file.file_size {
                Some(size) => ChunkedFetch::new(
                    stream,
                    index as i32,
                    size,
                    CHUNK,
                    download.lock,
                    download.remaining,
                ),
                None => ChunkedFetch::new_with_size_query(
                    stream,
                    index as i32,
                    CHUNK,
                    download.lock,
                    download.remaining,
                ),
            };
            let request = fetch.next_request().context("clipboard file size")?;
            ensure!(self.send(ClipboardMessage::SendFileContentsRequest(request)));
            download.fetch = Some(fetch);
            state.download = Some(download);
            return Ok(());
        }
        self.notice("files", download.id, state.offer, download.completed);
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
        if let Some(download) = state.download.take() {
            self.notice("receiveFailed", download.id, state.offer, vec![]);
        }
        self.notice("offer", 0, state.offer, vec![]);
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
        let Some((id, offer, representation)) = state.pending.take() else {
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
        let state = self.state.lock().expect("clipboard state");
        let paths = match request.data_id {
            Some(lock) => state.locks.get(&lock),
            None => match &state.local {
                Some(Local::Files(paths)) => Some(paths),
                _ => None,
            },
        };
        let response = paths
            .and_then(|files| files.get(usize::try_from(request.index).ok()?))
            .and_then(|path| file_response(path, &request).ok())
            .unwrap_or_else(|| FileContentsResponse::new_error(request.stream_id));
        let _ = self.send(ClipboardMessage::SendFileContentsResponse(response));
    }
    fn on_file_contents_response(&mut self, response: FileContentsResponse<'_>) {
        let mut state = self.state.lock().expect("clipboard state");
        if state
            .download
            .as_ref()
            .and_then(|download| download.fetch.as_ref())
            .is_none_or(|fetch| fetch.stream_id() != response.stream_id())
        {
            return;
        }
        let mut download = state.download.take().expect("clipboard file request");
        let id = download.id;
        let mut fetch = download.fetch.take().expect("clipboard file fetch");
        let result = match fetch.on_response(&response) {
            ChunkedFetchProgress::InProgress => {
                if fetch.next_request().is_some_and(|request| {
                    self.send(ClipboardMessage::SendFileContentsRequest(request))
                }) {
                    download.fetch = Some(fetch);
                    state.download = Some(download);
                    return;
                }
                false
            }
            ChunkedFetchProgress::Complete => {
                let index = download.completed.len();
                let bytes = fetch.into_data();
                download.remaining -= bytes.len() as u64;
                match self.save(id, index, &download.files[index].name, &bytes) {
                    Ok(path) => {
                        download.completed.push(path);
                        self.request_file(&mut state, download).is_ok()
                    }
                    Err(_) => false,
                }
            }
            ChunkedFetchProgress::Failed => false,
        };
        if !result {
            self.notice("receiveFailed", id, state.offer, vec![]);
        }
    }
    fn on_remote_file_list(&mut self, files: &[FileDescriptor], lock: Option<u32>) {
        let mut state = self.state.lock().expect("clipboard state");
        let Some((id, offer, Representation::Files)) = state.pending.take() else {
            return;
        };
        if id == 0 {
            return;
        }
        if offer != state.offer
            || !(1..=MAX_FILES).contains(&files.len())
            || files.iter().any(|file| {
                !safe_filename(&file.name)
                    || file
                        .attributes
                        .is_some_and(|flags| flags.contains(ClipboardFileAttributes::DIRECTORY))
            })
        {
            self.notice("receiveFailed", id, state.offer, vec![]);
            return;
        }
        if self
            .request_file(
                &mut state,
                Download {
                    id,
                    lock,
                    files: files.to_vec(),
                    completed: vec![],
                    fetch: None,
                    remaining: MAX_FILES_BYTES,
                },
            )
            .is_err()
        {
            self.notice("receiveFailed", id, state.offer, vec![]);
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
        && name.len() <= 255
        && !name.ends_with([' ', '.'])
        && !name
            .chars()
            .any(|c| c.is_control() || "/\\:<>*?\"|".contains(c))
        && !is_windows_device_name(name)
}

fn file_response(
    path: &Path,
    request: &FileContentsRequest,
) -> anyhow::Result<FileContentsResponse<'static>> {
    let mut file = File::open(path)?;
    let size = file.metadata()?.len();
    if request.flags == FileContentsFlags::SIZE {
        return Ok(FileContentsResponse::new_size_response(
            request.stream_id,
            size,
        ));
    }
    let count = u64::from(request.requested_size);
    ensure!(
        request.flags == FileContentsFlags::RANGE
            && count <= u64::from(CHUNK) * 4
            && request.position <= size
            && count <= size - request.position
    );
    file.seek(SeekFrom::Start(request.position))?;
    let mut bytes = vec![0; count as usize];
    file.read_exact(&mut bytes)?;
    Ok(FileContentsResponse::new_data_response(
        request.stream_id,
        bytes,
    ))
}
