use std::cell::{Cell, RefCell};
use std::collections::HashMap;
use std::rc::Rc;
use std::str::FromStr;
use std::sync::mpsc::Sender;

use dpi::PhysicalSize;
use euclid::Scale;
use servo::{
    Code, ConsoleLogLevel, Cursor, DeviceIntRect, DevicePoint, DeviceVector2D, EmbedderControl, EmbedderControlId, InputEvent,
    InputEventId, InputEventResult, Key, KeyState,
    KeyboardEvent, LoadStatus, Modifiers, MouseButton, MouseButtonAction, MouseButtonEvent, MouseLeftViewportEvent,
    MouseMoveEvent, RenderingContext, Servo, SoftwareRenderingContext, WebView, WebViewBuilder, WebViewDelegate,
    Scroll, WebViewPoint, WebViewVector, WheelDelta, WheelEvent, WheelMode,
};

use crate::frames::SharedFrames;
use crate::protocol::Event;

pub struct View {
    id: u32,
    webview: WebView,
    context: Rc<SoftwareRenderingContext>,
    delegate: Rc<Delegate>,
    events: Sender<Event>,
    frames: Option<SharedFrames>,
    generation: u32,
    visible: bool,
}

struct Delegate {
    id: u32,
    events: Sender<Event>,
    frame_ready: Cell<bool>,
    input_method: Cell<Option<EmbedderControlId>>,
    // Wheel events waiting for the page, scrolled by once it is known that no script prevented them
    pending_wheels: RefCell<HashMap<InputEventId, (DeviceVector2D, WebViewPoint)>>,
    scrolls: RefCell<Vec<(DeviceVector2D, WebViewPoint)>>,
}

impl WebViewDelegate for Delegate {
    fn notify_new_frame_ready(&self, _: WebView) {
        self.frame_ready.set(true);
    }

    fn notify_load_status_changed(&self, _: WebView, status: LoadStatus) {
        let (status, text) = match status {
            LoadStatus::Started => (0, "Loading"),
            LoadStatus::Complete => (1, "Running"),
            _ => return,
        };
        let _ = self.events.send(Event::LoadStatus { id: self.id, status, text: text.into() });
    }

    fn notify_input_event_handled(&self, _: WebView, event_id: InputEventId, result: InputEventResult) {
        if let Some((delta, point)) = self.pending_wheels.borrow_mut().remove(&event_id) {
            // Scrolling from inside this callback is ignored, so the main loop applies it after spinning
            if !result.contains(InputEventResult::DefaultPrevented) {
                self.scrolls.borrow_mut().push((delta, point));
            }
        }
    }

    fn notify_cursor_changed(&self, _: WebView, cursor: Cursor) {
        let _ = self.events.send(Event::Cursor { id: self.id, cursor: format!("{cursor:?}") });
    }

    fn show_console_message(&self, _: WebView, level: ConsoleLogLevel, message: String) {
        let level = match level {
            ConsoleLogLevel::Info => 1,
            ConsoleLogLevel::Warn => 2,
            ConsoleLogLevel::Error => 3,
            _ => 0,
        };
        let _ = self.events.send(Event::Console { id: self.id, level, message });
    }

    fn notify_crashed(&self, webview: WebView, reason: String, _: Option<String>) {
        let _ = self.events.send(Event::Crashed { id: self.id, reason });
        webview.reload();
    }

    // Servo asks for an input method whenever an editable element gains focus, which is the signal that typed keys
    // belong to the page. Other controls (select pickers, dialogs) are dropped, which dismisses them
    fn show_embedder_control(&self, _: WebView, control: EmbedderControl) {
        if let EmbedderControl::InputMethod(input) = control {
            self.input_method.set(Some(input.id()));
            let _ = self.events.send(Event::Keyboard { id: self.id, wants: true });
        }
    }

    fn hide_embedder_control(&self, _: WebView, control_id: EmbedderControlId) {
        if self.input_method.get() == Some(control_id) {
            self.input_method.set(None);
            let _ = self.events.send(Event::Keyboard { id: self.id, wants: false });
        }
    }
}

impl View {
    pub fn new(servo: &Servo, events: Sender<Event>, id: u32, width: u32, height: u32, scale: f32, visible: bool, url: &str) -> Option<Self> {
        let size = PhysicalSize::new(width.max(1), height.max(1));
        let context = match SoftwareRenderingContext::new(size) {
            Ok(context) => Rc::new(context),
            Err(error) => {
                let _ = events.send(Event::Log { level: 2, message: format!("view {id}: rendering context failed: {error:?}") });
                return None;
            }
        };
        let _ = context.make_current();
        let delegate = Rc::new(Delegate { id, events: events.clone(), frame_ready: Cell::new(true), input_method: Cell::new(None), pending_wheels: Default::default(), scrolls: Default::default() });
        let mut builder = WebViewBuilder::new(servo, context.clone())
            .delegate(delegate.clone())
            .hidpi_scale_factor(Scale::new(scale.clamp(0.25, 5.0)));
        if let Ok(parsed) = url::Url::parse(url) {
            builder = builder.url(parsed);
        }
        let webview = builder.build();
        if !visible {
            webview.hide();
        }
        Some(Self { id, webview, context, delegate, events, frames: None, generation: 0, visible })
    }

    pub fn navigate(&self, url: &str) {
        match url::Url::parse(url) {
            Ok(parsed) => self.webview.load(parsed),
            Err(error) => {
                let _ = self.events.send(Event::LoadStatus { id: self.id, status: 2, text: format!("Invalid URL: {error}") });
            }
        }
    }

    pub fn resize(&self, width: u32, height: u32) {
        self.webview.resize(PhysicalSize::new(width.max(1), height.max(1)));
        self.delegate.frame_ready.set(true);
    }

    pub fn set_scale(&self, scale: f32) {
        self.webview.set_hidpi_scale_factor(Scale::new(scale.clamp(0.25, 5.0)));
        self.delegate.frame_ready.set(true);
    }

    pub fn set_visible(&mut self, visible: bool) {
        self.visible = visible;
        if visible {
            self.webview.show();
            self.delegate.frame_ready.set(true);
        } else {
            self.webview.hide();
        }
    }

    pub fn is_visible(&self) -> bool {
        self.visible
    }

    pub fn reload(&self) {
        self.webview.reload();
    }

    pub fn set_focus(&self, focused: bool) {
        self.webview.set_focused(focused);
    }

    pub fn mouse_move(&self, x: f32, y: f32) {
        self.webview.notify_input_event(InputEvent::MouseMove(MouseMoveEvent::new(point(x, y))));
    }

    pub fn mouse_button(&self, action: u8, button: u8, x: f32, y: f32) {
        let action = if action == 0 { MouseButtonAction::Down } else { MouseButtonAction::Up };
        let button = match button {
            0 => MouseButton::Primary,
            1 => MouseButton::Auxiliary,
            2 => MouseButton::Secondary,
            3 => MouseButton::Back,
            4 => MouseButton::Forward,
            _ => return,
        };
        self.webview.notify_input_event(InputEvent::MouseButton(MouseButtonEvent::new(action, button, point(x, y))));
    }

    pub fn mouse_leave(&self) {
        self.webview.notify_input_event(InputEvent::MouseLeftViewport(MouseLeftViewportEvent::default()));
    }

    pub fn wheel(&self, dx: f32, dy: f32, x: f32, y: f32) {
        // The page sees the wheel event first, as in a browser, and scrolls unless a script prevents it
        let delta = WheelDelta { x: dx as f64, y: dy as f64, z: 0.0, mode: WheelMode::DeltaPixel };
        let id = self.webview.notify_input_event(InputEvent::Wheel(WheelEvent::new(delta, point(x, y), Modifiers::empty())));
        self.delegate.pending_wheels.borrow_mut().insert(id, (DeviceVector2D::new(dx, dy), point(x, y)));
    }

    pub fn key(&self, state: u8, modifiers: u32, repeat: bool, key: &str, code: &str) {
        let mut event = keyboard_types::KeyboardEvent::default();
        event.state = if state == 0 { KeyState::Down } else { KeyState::Up };
        event.key = Key::from_str(key).unwrap_or(Key::Character(key.to_string()));
        event.code = Code::from_str(code).unwrap_or(Code::Unidentified);
        event.repeat = repeat;
        let mut mods = Modifiers::empty();
        if modifiers & 1 != 0 {
            mods |= Modifiers::ALT;
        }
        if modifiers & 2 != 0 {
            mods |= Modifiers::CONTROL;
        }
        if modifiers & 4 != 0 {
            mods |= Modifiers::SHIFT;
        }
        if modifiers & 8 != 0 {
            mods |= Modifiers::META;
        }
        event.modifiers = mods;
        self.webview.notify_input_event(InputEvent::Keyboard(KeyboardEvent::new(event)));
    }

    // Paints and publishes the view when Servo has a new frame for it
    pub fn publish(&mut self, pid: u32) {
        for (delta, point) in self.delegate.scrolls.borrow_mut().drain(..) {
            self.webview.notify_scroll_event(Scroll::Delta(WebViewVector::Device(delta)), point);
        }
        if !self.visible || !self.delegate.frame_ready.replace(false) {
            return;
        }
        if self.context.make_current().is_err() {
            return;
        }
        self.webview.paint();
        let size = self.context.size();
        let Some(image) = self.context.read_to_image(DeviceIntRect::from_size(euclid::Size2D::new(size.width as i32, size.height as i32))) else {
            return;
        };
        let bytes = image.width() as usize * image.height() as usize * 4;
        if self.frames.as_ref().is_none_or(|frames| frames.capacity < bytes) {
            // Headroom, so dragging a window bigger does not make a new section on every step
            let capacity = bytes + bytes / 4;
            self.generation += 1;
            let name = format!("Local\\LoggingWayOverlay-{pid}-{}-{}", self.id, self.generation);
            self.frames = SharedFrames::create(name, capacity);
            match &self.frames {
                Some(frames) => {
                    let _ = self.events.send(Event::FrameBuffer { id: self.id, name: frames.name.clone(), capacity: frames.capacity as u32 });
                }
                None => {
                    let _ = self.events.send(Event::Log { level: 2, message: format!("view {}: shared memory of {capacity} bytes failed", self.id) });
                    return;
                }
            }
        }
        if let Some(frames) = &self.frames {
            frames.publish(image.as_raw(), image.width(), image.height());
        }
    }
}

fn point(x: f32, y: f32) -> WebViewPoint {
    WebViewPoint::Device(DevicePoint::new(x, y))
}
