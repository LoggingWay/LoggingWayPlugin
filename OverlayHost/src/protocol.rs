// Wire format shared with LoggingWayPlugin/Overlay/Browser/OverlayProtocol.cs. Every message is a little-endian
// u32 length (of what follows), a u8 type, then the fields in order. Strings are a u32 byte length and UTF-8.
// Bump PROTOCOL_VERSION whenever a message changes, the plugin refuses a helper with another version

use std::io::{self, Read, Write};

pub const PROTOCOL_VERSION: u32 = 1;
const MAX_MESSAGE: usize = 1 << 20;

pub enum Command {
    CreateView { id: u32, width: u32, height: u32, scale: f32, visible: bool, url: String },
    DestroyView { id: u32 },
    Navigate { id: u32, url: String },
    Resize { id: u32, width: u32, height: u32 },
    SetScale { id: u32, scale: f32 },
    SetVisible { id: u32, visible: bool },
    Reload { id: u32 },
    SetFocus { id: u32, focused: bool },
    MouseMove { id: u32, x: f32, y: f32 },
    // action: 0 down, 1 up. button: 0 primary, 1 middle, 2 secondary, 3 back, 4 forward
    MouseButton { id: u32, action: u8, button: u8, x: f32, y: f32 },
    MouseLeave { id: u32 },
    // Pixels, positive y scrolls down
    Wheel { id: u32, dx: f32, dy: f32, x: f32, y: f32 },
    // state: 0 down, 1 up. key and code are W3C KeyboardEvent.key and .code values. modifiers: 1 alt, 2 ctrl, 4 shift, 8 meta
    Key { id: u32, state: u8, modifiers: u32, repeat: bool, key: String, code: String },
    Shutdown,
}

pub enum Event {
    Hello { servo_version: String },
    // A new shared memory section for a view's frames, see frames.rs for its layout
    FrameBuffer { id: u32, name: String, capacity: u32 },
    // status: 0 loading, 1 complete, 2 failed
    LoadStatus { id: u32, status: u8, text: String },
    Cursor { id: u32, cursor: String },
    // level: 0 log/debug, 1 info, 2 warn, 3 error
    Console { id: u32, level: u8, message: String },
    Crashed { id: u32, reason: String },
    // An editable element has focus, so typed keys belong to the page
    Keyboard { id: u32, wants: bool },
    // level: 0 info, 1 warning, 2 error
    Log { level: u8, message: String },
}

struct Reader<'a> {
    data: &'a [u8],
}

impl Reader<'_> {
    fn take(&mut self, n: usize) -> io::Result<&[u8]> {
        if self.data.len() < n {
            return Err(io::Error::new(io::ErrorKind::InvalidData, "message too short"));
        }
        let (head, rest) = self.data.split_at(n);
        self.data = rest;
        Ok(head)
    }
    fn u8(&mut self) -> io::Result<u8> {
        Ok(self.take(1)?[0])
    }
    fn u32(&mut self) -> io::Result<u32> {
        Ok(u32::from_le_bytes(self.take(4)?.try_into().unwrap()))
    }
    fn f32(&mut self) -> io::Result<f32> {
        Ok(f32::from_le_bytes(self.take(4)?.try_into().unwrap()))
    }
    fn bool(&mut self) -> io::Result<bool> {
        Ok(self.u8()? != 0)
    }
    fn string(&mut self) -> io::Result<String> {
        let len = self.u32()? as usize;
        String::from_utf8(self.take(len)?.to_vec()).map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "invalid UTF-8"))
    }
}

pub fn read_command(stream: &mut impl Read) -> io::Result<Command> {
    let mut len = [0u8; 4];
    stream.read_exact(&mut len)?;
    let len = u32::from_le_bytes(len) as usize;
    if len == 0 || len > MAX_MESSAGE {
        return Err(io::Error::new(io::ErrorKind::InvalidData, "bad message length"));
    }
    let mut buffer = vec![0u8; len];
    stream.read_exact(&mut buffer)?;
    let mut r = Reader { data: &buffer[1..] };
    Ok(match buffer[0] {
        1 => Command::CreateView { id: r.u32()?, width: r.u32()?, height: r.u32()?, scale: r.f32()?, visible: r.bool()?, url: r.string()? },
        2 => Command::DestroyView { id: r.u32()? },
        3 => Command::Navigate { id: r.u32()?, url: r.string()? },
        4 => Command::Resize { id: r.u32()?, width: r.u32()?, height: r.u32()? },
        5 => Command::SetScale { id: r.u32()?, scale: r.f32()? },
        6 => Command::SetVisible { id: r.u32()?, visible: r.bool()? },
        7 => Command::Reload { id: r.u32()? },
        8 => Command::SetFocus { id: r.u32()?, focused: r.bool()? },
        9 => Command::MouseMove { id: r.u32()?, x: r.f32()?, y: r.f32()? },
        10 => Command::MouseButton { id: r.u32()?, action: r.u8()?, button: r.u8()?, x: r.f32()?, y: r.f32()? },
        11 => Command::MouseLeave { id: r.u32()? },
        12 => Command::Wheel { id: r.u32()?, dx: r.f32()?, dy: r.f32()?, x: r.f32()?, y: r.f32()? },
        13 => Command::Key { id: r.u32()?, state: r.u8()?, modifiers: r.u32()?, repeat: r.bool()?, key: r.string()?, code: r.string()? },
        14 => Command::Shutdown,
        other => return Err(io::Error::new(io::ErrorKind::InvalidData, format!("unknown command {other}"))),
    })
}

struct Writer(Vec<u8>);

impl Writer {
    fn u8(&mut self, v: u8) -> &mut Self {
        self.0.push(v);
        self
    }
    fn u32(&mut self, v: u32) -> &mut Self {
        self.0.extend_from_slice(&v.to_le_bytes());
        self
    }
    fn bool(&mut self, v: bool) -> &mut Self {
        self.u8(v as u8)
    }
    fn string(&mut self, v: &str) -> &mut Self {
        self.u32(v.len() as u32);
        self.0.extend_from_slice(v.as_bytes());
        self
    }
}

pub fn write_event(stream: &mut impl Write, event: &Event) -> io::Result<()> {
    let mut w = Writer(vec![0, 0, 0, 0]);
    match event {
        Event::Hello { servo_version } => w.u8(100).u32(PROTOCOL_VERSION).string(servo_version),
        Event::FrameBuffer { id, name, capacity } => w.u8(101).u32(*id).string(name).u32(*capacity),
        Event::LoadStatus { id, status, text } => w.u8(102).u32(*id).u8(*status).string(text),
        Event::Cursor { id, cursor } => w.u8(103).u32(*id).string(cursor),
        Event::Console { id, level, message } => w.u8(104).u32(*id).u8(*level).string(message),
        Event::Crashed { id, reason } => w.u8(105).u32(*id).string(reason),
        Event::Keyboard { id, wants } => w.u8(106).u32(*id).bool(*wants),
        Event::Log { level, message } => w.u8(107).u8(*level).string(message),
    };
    let len = (w.0.len() - 4) as u32;
    w.0[..4].copy_from_slice(&len.to_le_bytes());
    stream.write_all(&w.0)?;
    stream.flush()
}
