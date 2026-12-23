// Out-of-process browser for LoggingWay's in-game overlays. Servo can only be created once per process (its options
// and SpiderMonkey are process wide), so it runs here instead of in the game: a plugin reload or a crash just starts
// a new helper. The plugin starts it with two named pipes, one per direction, because reads and writes on one
// synchronous pipe handle would block each other

mod frames;
mod protocol;
mod view;

use std::collections::HashMap;
use std::fs::OpenOptions;
use std::io::{BufReader, BufWriter};
use std::path::PathBuf;
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Condvar, Mutex};
use std::time::Duration;

use servo::{EventLoopWaker, Opts, Preferences, ServoBuilder};

use protocol::{Command, Event};
use view::View;

const SERVO_VERSION: &str = "0.9.0";
const ACTIVE_INTERVAL: Duration = Duration::from_millis(16);
// Timers and sockets still run while every overlay is hidden, they just don't paint
const IDLE_INTERVAL: Duration = Duration::from_millis(100);

#[derive(Default)]
struct Signal {
    woken: Mutex<bool>,
    condvar: Condvar,
}

impl Signal {
    fn wake(&self) {
        *self.woken.lock().unwrap() = true;
        self.condvar.notify_one();
    }

    fn wait(&self, timeout: Duration) {
        let guard = self.woken.lock().unwrap();
        let (mut guard, _) = self.condvar.wait_timeout_while(guard, timeout, |woken| !*woken).unwrap();
        *guard = false;
    }
}

#[derive(Clone)]
struct Waker(Arc<Signal>);

impl EventLoopWaker for Waker {
    fn clone_box(&self) -> Box<dyn EventLoopWaker> {
        Box::new(self.clone())
    }

    fn wake(&self) {
        self.0.wake();
    }
}

struct Args {
    pipe_in: String,
    pipe_out: String,
    storage: Option<PathBuf>,
}

fn parse_args() -> Option<Args> {
    let mut args = std::env::args().skip(1);
    let (mut pipe_in, mut pipe_out, mut storage) = (None, None, None);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--pipe-in" => pipe_in = args.next(),
            "--pipe-out" => pipe_out = args.next(),
            "--storage" => storage = args.next().map(PathBuf::from),
            _ => {}
        }
    }
    Some(Args { pipe_in: pipe_in?, pipe_out: pipe_out?, storage })
}

fn main() {
    let Some(args) = parse_args() else {
        eprintln!("usage: LoggingWayOverlay --pipe-in <name> --pipe-out <name> [--storage <dir>]");
        std::process::exit(2);
    };
    let _ = rustls::crypto::aws_lc_rs::default_provider().install_default();

    let pipe_path = |name: &str| format!(r"\\.\pipe\{name}");
    let input = OpenOptions::new().read(true).open(pipe_path(&args.pipe_in)).expect("open command pipe");
    let output = OpenOptions::new().write(true).open(pipe_path(&args.pipe_out)).expect("open event pipe");

    let (events, event_queue) = mpsc::channel::<Event>();
    std::thread::Builder::new()
        .name("event writer".into())
        .spawn(move || {
            let mut output = BufWriter::new(output);
            for event in event_queue {
                if protocol::write_event(&mut output, &event).is_err() {
                    std::process::exit(0);
                }
            }
        })
        .unwrap();

    let signal = Arc::new(Signal::default());
    let (commands, command_queue) = mpsc::channel::<Command>();
    {
        let signal = signal.clone();
        std::thread::Builder::new()
            .name("command reader".into())
            .spawn(move || {
                let mut input = BufReader::new(input);
                // The plugin closing its end, or anything unreadable, ends the helper
                let command = loop {
                    match protocol::read_command(&mut input) {
                        Ok(command) => {
                            if commands.send(command).is_err() {
                                return;
                            }
                            signal.wake();
                        }
                        Err(_) => break Command::Shutdown,
                    }
                };
                let _ = commands.send(command);
                signal.wake();
            })
            .unwrap();
    }

    run(args.storage, events, command_queue, signal);
}

fn run(storage: Option<PathBuf>, events: Sender<Event>, commands: Receiver<Command>, signal: Arc<Signal>) {
    let mut opts = Opts::default();
    opts.config_dir = storage;
    let mut preferences = Preferences::default();
    // Pages without a background stay see-through, the overlay windows composite them over the game
    preferences.shell_background_color_rgba = [0.0, 0.0, 0.0, 0.0];
    let servo = ServoBuilder::default()
        .opts(opts)
        .preferences(preferences)
        .event_loop_waker(Box::new(Waker(signal.clone())))
        .build();
    let _ = events.send(Event::Hello { servo_version: SERVO_VERSION.into() });

    let pid = std::process::id();
    let mut views: HashMap<u32, View> = HashMap::new();
    loop {
        let interval = if views.values().any(View::is_visible) { ACTIVE_INTERVAL } else { IDLE_INTERVAL };
        signal.wait(interval);

        while let Ok(command) = commands.try_recv() {
            if !handle(command, &servo, &events, &mut views) {
                drop(views);
                drop(servo);
                return;
            }
        }
        servo.spin_event_loop();
        for view in views.values_mut() {
            view.publish(pid);
        }
    }
}

// Returns false on shutdown
fn handle(command: Command, servo: &servo::Servo, events: &Sender<Event>, views: &mut HashMap<u32, View>) -> bool {
    match command {
        Command::CreateView { id, width, height, scale, visible, url } => {
            if let Some(view) = View::new(servo, events.clone(), id, width, height, scale, visible, &url) {
                views.insert(id, view);
            }
        }
        Command::DestroyView { id } => {
            views.remove(&id);
        }
        Command::Shutdown => return false,
        other => {
            let id = match &other {
                Command::Navigate { id, .. }
                | Command::Resize { id, .. }
                | Command::SetScale { id, .. }
                | Command::SetVisible { id, .. }
                | Command::Reload { id }
                | Command::SetFocus { id, .. }
                | Command::MouseMove { id, .. }
                | Command::MouseButton { id, .. }
                | Command::MouseLeave { id }
                | Command::Wheel { id, .. }
                | Command::Key { id, .. } => *id,
                _ => return true,
            };
            let Some(view) = views.get_mut(&id) else {
                return true;
            };
            match other {
                Command::Navigate { url, .. } => view.navigate(&url),
                Command::Resize { width, height, .. } => view.resize(width, height),
                Command::SetScale { scale, .. } => view.set_scale(scale),
                Command::SetVisible { visible, .. } => view.set_visible(visible),
                Command::Reload { .. } => view.reload(),
                Command::SetFocus { focused, .. } => view.set_focus(focused),
                Command::MouseMove { x, y, .. } => view.mouse_move(x, y),
                Command::MouseButton { action, button, x, y, .. } => view.mouse_button(action, button, x, y),
                Command::MouseLeave { .. } => view.mouse_leave(),
                Command::Wheel { dx, dy, x, y, .. } => view.wheel(dx, dy, x, y),
                Command::Key { state, modifiers, repeat, key, code, .. } => view.key(state, modifiers, repeat, &key, &code),
                _ => {}
            }
        }
    }
    true
}
