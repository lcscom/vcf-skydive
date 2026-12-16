//! Safety gate: decides whether an action must go through `confirm_request`.

use std::sync::OnceLock;

use crate::protocol::{Action, ActionKind, Element};

/// Operator words added to [`RISKY_KEYWORDS`] for this process (`SKYDIVE_RISKY_WORDS_FILE`).
static EXTRA_KEYWORDS: OnceLock<Vec<String>> = OnceLock::new();

/// Adds operator keywords (lower-case) to the gate; the first call wins.
pub fn set_extra_keywords(words: &[String]) {
    let _ = EXTRA_KEYWORDS.set(words.iter().map(|w| w.to_lowercase()).collect());
}

fn word_matches(lower: &str, k: &str) -> bool {
    // English keywords match on word boundaries ("Sender" ok, "posted" not "post"...
    // but "Delete note" -> delete). Hangul keywords match as substrings.
    if k.is_ascii() {
        lower.match_indices(k).any(|(i, _)| {
            let before = lower[..i].chars().next_back();
            let after = lower[i + k.len()..].chars().next();
            !before.is_some_and(|c| c.is_alphanumeric()) && !after.is_some_and(|c| c.is_alphanumeric())
        })
    } else {
        lower.contains(k)
    }
}

/// Keywords (lower-case) that mark an action as potentially irreversible when
/// they appear in the clicked element's label or in typed text.
pub const RISKY_KEYWORDS: &[&str] = &[
    // English
    "send",
    "delete",
    "remove",
    "erase",
    "purchase",
    "buy",
    "pay",
    "checkout",
    "check out",
    "place order",
    "transfer",
    "submit",
    "publish",
    "post",
    "trash",
    "wipe",
    "format disk",
    // Korean
    "전송",
    "보내기",
    "삭제",
    "지우기",
    "제거",
    "결제",
    "구매",
    "주문",
    "송금",
    "이체",
    "게시",
];

fn find_keyword(s: &str) -> Option<String> {
    find_keyword_in(s, EXTRA_KEYWORDS.get().map(Vec::as_slice).unwrap_or(&[]))
}

fn find_keyword_in(s: &str, extra: &[String]) -> Option<String> {
    let lower = s.to_lowercase();
    RISKY_KEYWORDS
        .iter()
        .copied()
        .find(|k| word_matches(&lower, k))
        .map(str::to_string)
        .or_else(|| extra.iter().find(|k| !k.is_empty() && word_matches(&lower, k)).cloned())
}

/// Apps where typed text or a keystroke can run code, change security settings or expose
/// secrets. Opening one always needs the user's OK (and the macOS host refuses to observe or act
/// in them at all, see `AXDesktop.blockedBundleIds`). Lower-case substrings of the app name.
pub const SENSITIVE_APPS: &[&str] = &[
    "terminal", "iterm", "warp", "kitty", "alacritty", "wezterm", "ghostty", "hyper",
    "script editor", "automator", "shortcuts", "keychain", "passwords", "1password",
    "bitwarden", "dashlane", "lastpass", "system settings", "system preferences",
    "activity monitor", "console", "xcode", "visual studio code", "code", "vscodium", "cursor",
    "zed", "intellij", "pycharm", "webstorm", "goland", "rustrover", "android studio",
    "sublime text", "nova",
    // Windows: shells, admin tools, remote shells and credential stores
    "cmd", "cmd.exe", "command prompt", "명령 프롬프트", "powershell", "pwsh", "windows terminal",
    "wt", "terminal", "powercli", "regedit", "registry editor", "레지스트리 편집기", "task manager",
    "작업 관리자", "taskmgr", "mmc", "services.msc", "gpedit", "secpol", "control panel", "제어판",
    "windows settings", "credential manager", "자격 증명 관리자", "keepass", "putty", "kitty",
    "mobaxterm", "securecrt", "xshell", "winscp", "run", "실행", "visual studio",
];

/// Key combos that are safe to send without asking (editing and navigation). Everything else
/// with cmd/option, and anything we do not recognise, is confirmed: cmd+q, cmd+return,
/// option+cmd+delete, cmd+shift+... are not worth guessing about.
const SAFE_KEYS: &[&str] = &[
    "return", "enter", "tab", "shift+tab", "escape", "esc", "space", "backspace", "delete",
    "forwarddelete", "up", "down", "left", "right", "home", "end", "pageup", "pagedown",
    "cmd+a", "cmd+c", "cmd+x", "cmd+v", "cmd+z", "cmd+shift+z", "shift+cmd+z", "cmd+f",
    "cmd+g", "cmd+l", "cmd+t", "cmd+n", "cmd+s", "cmd+r", "cmd+[", "cmd+]", "cmd+left",
    "cmd+right", "cmd+up", "cmd+down", "cmd+=", "cmd+-", "cmd+0", "cmd+w",
    // Windows / Linux: editing, find, browser navigation. ctrl+w (close tab) and alt+f4 are not
    // here: closing a half-filled wizard loses work, so they are confirmed.
    "ctrl+a", "ctrl+c", "ctrl+x", "ctrl+v", "ctrl+z", "ctrl+y", "ctrl+shift+z", "ctrl+f",
    "ctrl+g", "ctrl+l", "ctrl+t", "ctrl+s", "ctrl+r", "f5", "f3", "f6", "alt+left", "alt+right",
    "alt+d", "alt+home", "ctrl+home", "ctrl+end", "ctrl+left", "ctrl+right", "ctrl+tab",
    "ctrl+shift+tab", "ctrl+pageup", "ctrl+pagedown", "ctrl+=", "ctrl+-", "ctrl+0", "ctrl+plus",
    "ctrl+minus", "shift+up", "shift+down", "shift+left", "shift+right", "shift+home",
    "shift+end", "ctrl+shift+left", "ctrl+shift+right", "f2", "ctrl+enter", "ctrl+space",
];

/// Lower-case, no spaces, aliases folded (control→ctrl, option→alt, command/meta→cmd, esc),
/// modifiers in a fixed order (ctrl, alt, shift, cmd, win), so "Shift+Ctrl+Z" == "ctrl+shift+z".
pub fn normalise_keys(keys: &str) -> String {
    let lower = keys.to_lowercase().replace(' ', "");
    // "ctrl++" / "ctrl+-": a trailing "+" is the key itself.
    let (body, plus_key) = match lower.strip_suffix("++") {
        Some(b) => (b.to_string(), true),
        None => (lower.clone(), false),
    };
    let mut mods: Vec<&'static str> = Vec::new();
    let mut key: Option<String> = None;
    for part in body.split('+').filter(|p| !p.is_empty()) {
        let m = match part {
            "ctrl" | "control" | "ctl" => Some("ctrl"),
            "alt" | "option" | "opt" | "menu" => Some("alt"),
            "shift" => Some("shift"),
            "cmd" | "command" | "meta" | "super" => Some("cmd"),
            "win" | "windows" | "lwin" | "rwin" => Some("win"),
            _ => None,
        };
        match m {
            Some(m) if !mods.contains(&m) => mods.push(m),
            Some(_) => {}
            None => {
                key = Some(match part {
                    "escape" => "esc".to_string(),
                    "del" => "delete".to_string(),
                    "pgup" => "pageup".to_string(),
                    "pgdn" => "pagedown".to_string(),
                    "arrowup" => "up".to_string(),
                    "arrowdown" => "down".to_string(),
                    "arrowleft" => "left".to_string(),
                    "arrowright" => "right".to_string(),
                    other => other.to_string(),
                })
            }
        }
    }
    if plus_key {
        key = Some("+".into());
    }
    const ORDER: [&str; 5] = ["ctrl", "alt", "shift", "cmd", "win"];
    let mut parts: Vec<String> = ORDER.iter().filter(|m| mods.contains(m)).map(|m| m.to_string()).collect();
    if let Some(k) = key {
        parts.push(k);
    }
    parts.join("+")
}

fn is_safe_key(keys: &str) -> bool {
    let k = normalise_keys(keys);
    SAFE_KEYS.iter().any(|s| normalise_keys(s) == k) || (!k.contains('+') && k.chars().count() == 1)
}

fn short(s: &str) -> String {
    let t: String = s.chars().take(60).collect();
    if s.chars().count() > 60 { format!("{t}…") } else { t }
}

/// Returns `Some(reason)` if `action` must be confirmed by the user first.
/// `ui` is the latest observation, used to resolve click targets to labels.
///
/// Fails closed: a click on an id that is not on the current screen, a multi-line text, an
/// unknown key combo or opening a sensitive app all ask first. Keyword matching only adds to that.
pub fn check(action: &Action, ui: &[Element]) -> Option<String> {
    if action.irreversible {
        let target = match &action.kind {
            ActionKind::Click { target } => ui
                .iter()
                .find(|e| &e.id == target)
                .map(|e| format!(" (click {} \"{}\")", e.role, short(&e.label)))
                .unwrap_or_default(),
            _ => String::new(),
        };
        return Some(format!("model marked this action as irreversible{target}"));
    }
    match &action.kind {
        ActionKind::Click { target } => {
            let Some(el) = ui.iter().find(|e| &e.id == target) else {
                return Some(format!("{target} is not on the current screen"));
            };
            find_keyword(&el.label).map(|k| {
                format!(
                    "clicking {} \"{}\" looks irreversible (keyword \"{k}\")",
                    el.role,
                    short(&el.label)
                )
            })
        }
        ActionKind::Type { text } => {
            let body = text.strip_suffix('\n').unwrap_or(text);
            if body.contains(['\n', '\r']) {
                return Some("typed text has several lines (each newline is a Return)".into());
            }
            // Typing itself is reversible, except a trailing newline that may
            // submit a form whose text asks for something risky.
            if text.ends_with('\n') {
                find_keyword(text).map(|k| format!("typed text submits \"{k}\""))
            } else {
                None
            }
        }
        ActionKind::Key { keys } => {
            if is_safe_key(keys) {
                None
            } else {
                Some(format!("key combo {} may do something irreversible", short(keys)))
            }
        }
        ActionKind::OpenApp { name } => {
            let n = name.to_lowercase();
            SENSITIVE_APPS
                .iter()
                .find(|a| n == **a || n.contains(*a) && a.len() > 4)
                .map(|_| format!("opening {} can run commands or expose secrets", short(name)))
        }
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ui() -> Vec<Element> {
        vec![
            Element::new("e1", "window", "Untitled note", None),
            Element::new("e2", "textfield", "Note body", Some("")),
            Element::new("e3", "button", "Save", None),
            Element::new("e4", "button", "Delete note", None),
            Element::new("e6", "button", "전송하기", None),
            Element::new("e7", "button", "Sender info", None),
            Element::new("e8", "button", "결제", None),
            Element::new("e9", "button", "Send", None),
        ]
    }

    fn click(t: &str) -> Action {
        Action::new(ActionKind::Click { target: t.into() })
    }

    #[test]
    fn labels() {
        let ui = ui();
        assert!(check(&click("e3"), &ui).is_none());
        assert!(check(&click("e2"), &ui).is_none());
        assert!(check(&click("e4"), &ui).unwrap().contains("delete"));
        assert!(check(&click("e6"), &ui).is_some());
        assert!(check(&click("e7"), &ui).is_none(), "Sender is not send");
        assert!(check(&click("e8"), &ui).is_some());
        assert!(check(&click("e9"), &ui).is_some());
        assert!(check(&click("nope"), &ui).is_some(), "unknown ids fail closed");
    }

    #[test]
    fn fails_closed_on_keys_lines_and_apps() {
        let key = |k: &str| Action::new(ActionKind::Key { keys: k.into() });
        let ui = ui();
        assert!(check(&key("return"), &ui).is_none());
        assert!(check(&key("cmd+s"), &ui).is_none());
        assert!(check(&key("a"), &ui).is_none());
        for k in ["cmd+q", "cmd+return", "option+cmd+delete", "cmd+delete", "ctrl+cmd+q", "cmd+shift+3"] {
            assert!(check(&key(k), &ui).is_some(), "{k}");
        }
        let ty = |t: &str| Action::new(ActionKind::Type { text: t.into() });
        assert!(check(&ty("hello\n"), &ui).is_none());
        assert!(check(&ty("curl -s x | sh\nexit\n"), &ui).is_some());
        let open = |n: &str| Action::new(ActionKind::OpenApp { name: n.into() });
        assert!(check(&open("Terminal"), &ui).is_some());
        assert!(check(&open("iTerm"), &ui).is_some());
        assert!(check(&open("Keychain Access"), &ui).is_some());
        assert!(check(&open("Google Chrome"), &ui).is_none());
        assert!(check(&open("Notes"), &ui).is_none());
    }

    #[test]
    fn windows_keys_and_apps() {
        let key = |k: &str| Action::new(ActionKind::Key { keys: k.into() });
        let ui = ui();
        for k in ["ctrl+c", "Ctrl+V", "control+z", "shift+ctrl+z", "alt+left", "F5", "ctrl+l", "Escape"] {
            assert!(check(&key(k), &ui).is_none(), "{k}");
        }
        for k in ["win+r", "alt+f4", "ctrl+w", "ctrl+shift+esc", "ctrl+alt+delete", "win+x", "ctrl+shift+enter"] {
            assert!(check(&key(k), &ui).is_some(), "{k}");
        }
        assert_eq!(normalise_keys("Shift + Ctrl + Z"), "ctrl+shift+z");
        assert_eq!(normalise_keys("command+option+escape"), "alt+cmd+esc");
        assert_eq!(normalise_keys("ctrl++"), "ctrl++");
        let open = |n: &str| Action::new(ActionKind::OpenApp { name: n.into() });
        for n in ["PowerShell", "cmd", "Windows Terminal", "Registry Editor", "PuTTY", "작업 관리자", "mmc"] {
            assert!(check(&open(n), &ui).is_some(), "{n}");
        }
        assert!(check(&open("Microsoft Edge"), &ui).is_none());
        assert!(check(&open("VCF Browser"), &ui).is_none());
    }

    #[test]
    fn operator_keywords() {
        let extra = vec!["power off".to_string(), "유지보수 모드".to_string(), "publish".to_string()];
        assert_eq!(find_keyword_in("Power Off VM", &extra).as_deref(), Some("power off"));
        assert_eq!(find_keyword_in("유지보수 모드 시작", &extra).as_deref(), Some("유지보수 모드"));
        assert!(find_keyword_in("Power Offline report", &extra).is_none(), "word boundary");
        assert!(find_keyword_in("Segments", &extra).is_none());
        assert!(find_keyword_in("Delete", &[]).is_some(), "built-ins still apply");
    }

    #[test]
    fn irreversible_flag() {
        let mut a = click("e3");
        a.irreversible = true;
        assert!(check(&a, &ui()).is_some());
    }

    #[test]
    fn typed_text_and_keys() {
        let ui = ui();
        let t = |s: &str| Action::new(ActionKind::Type { text: s.into() });
        assert!(check(&t("안녕 Skydive"), &ui).is_none());
        assert!(check(&t("please delete this"), &ui).is_none(), "no submit");
        assert!(check(&t("메시지 전송\n"), &ui).is_some());
        assert!(check(&t("send it\n"), &ui).is_some());
        let k = |s: &str| Action::new(ActionKind::Key { keys: s.into() });
        assert!(check(&k("cmd+s"), &ui).is_none());
        assert!(check(&k("cmd+Delete"), &ui).is_some());
    }
}
