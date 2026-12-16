//! Configuration from the environment (see the table in docs/PROTOCOL.md).

use std::fmt;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ApiMode {
    /// OpenAI-compatible `POST {base}/chat/completions`.
    OpenAi,
    /// Anthropic-compatible `POST {base}/messages`.
    Anthropic,
}

impl ApiMode {
    pub fn parse(s: &str) -> Option<Self> {
        match s.trim().to_ascii_lowercase().as_str() {
            "openai" | "" => Some(ApiMode::OpenAi),
            "anthropic" => Some(ApiMode::Anthropic),
            _ => None,
        }
    }
}

/// Desktop the host drives; selects the prompt wording (shortcut keys) and nothing else.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Platform {
    MacOs,
    Windows,
}

impl Platform {
    pub fn parse(s: &str) -> Option<Self> {
        match s.trim().to_ascii_lowercase().as_str() {
            "" | "macos" | "mac" | "darwin" => Some(Platform::MacOs),
            "windows" | "win" | "win32" => Some(Platform::Windows),
            _ => None,
        }
    }
}

/// Largest operator profile (prompt addendum) accepted; it is sent on every request.
pub const MAX_PROMPT_EXTRA_BYTES: usize = 64 * 1024;

#[derive(Clone)]
pub struct Config {
    pub base_url: String,
    /// Never logged; `Debug` redacts it.
    pub api_key: Option<String>,
    pub model: String,
    pub api: ApiMode,
    /// Empty string => field omitted from the request.
    pub reasoning_effort: String,
    pub allow_han: bool,
    pub max_tokens: u32,
    pub max_steps: u32,
    pub send_screenshot: bool,
    /// Cut the LLM stream after a screen-changing action and re-observe.
    pub reobserve_after_nav: bool,
    /// Earlier turns (user+assistant pairs) sent as conversation context.
    pub memory_turns: usize,
    /// Live mode: timeline size (chars) that triggers compaction.
    pub context_chars: usize,
    /// Live mode: longest wait for the screen to settle after a screen-changing action.
    pub settle_max_ms: u64,
    /// Desktop the host drives (`SKYDIVE_PLATFORM`).
    pub platform: Platform,
    /// Operator profile appended to the system prompt (`SKYDIVE_PROMPT_EXTRA_FILE`), e.g. how
    /// the VCF / NSX / Avi consoles are laid out. Fixed for the process, so the prefix stays cached.
    pub prompt_extra: String,
    /// Extra words that send a click or a submit through the confirm gate
    /// (`SKYDIVE_RISKY_WORDS_FILE`, one per line, `#` comments).
    pub extra_risky_words: Vec<String>,
    /// PEM file with extra trust anchors for the LLM endpoint (`SKYDIVE_CA_FILE`), for an
    /// internal CA. The OS trust store is used as well.
    pub ca_file: Option<String>,
    /// Ignore `HTTPS_PROXY` & co. for the LLM endpoint (`SKYDIVE_NO_PROXY=1`).
    pub no_proxy: bool,
}

impl fmt::Debug for Config {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Config")
            .field("base_url", &self.base_url)
            .field("api_key", &self.api_key.as_ref().map(|_| "<redacted>"))
            .field("model", &self.model)
            .field("api", &self.api)
            .field("reasoning_effort", &self.reasoning_effort)
            .field("allow_han", &self.allow_han)
            .field("max_tokens", &self.max_tokens)
            .field("max_steps", &self.max_steps)
            .field("send_screenshot", &self.send_screenshot)
            .field("reobserve_after_nav", &self.reobserve_after_nav)
            .field("memory_turns", &self.memory_turns)
            .field("context_chars", &self.context_chars)
            .field("settle_max_ms", &self.settle_max_ms)
            .field("platform", &self.platform)
            .field("prompt_extra_bytes", &self.prompt_extra.len())
            .field("extra_risky_words", &self.extra_risky_words.len())
            .field("ca_file", &self.ca_file)
            .field("no_proxy", &self.no_proxy)
            .finish()
    }
}

pub const DEFAULT_BASE_URL: &str = "http://127.0.0.1:30590/v1";
pub const DEFAULT_MODEL: &str = "qwen4-35b-a3b";

impl Default for Config {
    fn default() -> Self {
        Config {
            base_url: DEFAULT_BASE_URL.into(),
            api_key: None,
            model: DEFAULT_MODEL.into(),
            api: ApiMode::OpenAi,
            reasoning_effort: "low".into(),
            allow_han: false,
            max_tokens: 1024,
            max_steps: 20,
            send_screenshot: false,
            reobserve_after_nav: true,
            memory_turns: 16,
            context_chars: 120_000,
            settle_max_ms: 3000,
            platform: Platform::MacOs,
            prompt_extra: String::new(),
            extra_risky_words: Vec::new(),
            ca_file: None,
            no_proxy: false,
        }
    }
}

impl Config {
    pub fn from_env() -> anyhow::Result<Self> {
        Self::from_lookup_with_files(|k| std::env::var(k).ok(), |p| std::fs::read_to_string(p))
    }

    /// [`Config::from_lookup`] without file settings (tests that do not touch the disk).
    pub fn from_lookup(get: impl Fn(&str) -> Option<String>) -> anyhow::Result<Self> {
        Self::from_lookup_with_files(get, |p| {
            Err(std::io::Error::new(std::io::ErrorKind::NotFound, p.to_string()))
        })
    }

    /// Testable variant of [`Config::from_env`]; `read` loads the files the settings name.
    pub fn from_lookup_with_files(
        get: impl Fn(&str) -> Option<String>,
        read: impl Fn(&str) -> std::io::Result<String>,
    ) -> anyhow::Result<Self> {
        let d = Config::default();
        let non_empty = |k: &str| get(k).filter(|v| !v.trim().is_empty());
        let flag = |k: &str| matches!(get(k).as_deref().map(str::trim), Some("1" | "true" | "yes"));
        let api = match get("SKYDIVE_LLM_API") {
            Some(v) => ApiMode::parse(&v).ok_or_else(|| {
                anyhow::anyhow!("SKYDIVE_LLM_API must be openai or anthropic, got {v:?}")
            })?,
            None => d.api,
        };
        let num = |k: &str, def: u32| -> anyhow::Result<u32> {
            match non_empty(k) {
                Some(v) => v
                    .trim()
                    .parse()
                    .map_err(|_| anyhow::anyhow!("{k} must be an integer")),
                None => Ok(def),
            }
        };
        let base_url = non_empty("SKYDIVE_LLM_BASE_URL")
            .map(|s| s.trim().trim_end_matches('/').to_string())
            .unwrap_or(d.base_url);
        let api_key = non_empty("SKYDIVE_LLM_API_KEY");
        // The key goes out as a bearer token and every request carries the screen's contents:
        // plain HTTP only to this machine (or a tunnel ending here), unless explicitly allowed.
        if api_key.is_some() && !is_loopback_or_https(&base_url) && !flag("SKYDIVE_ALLOW_INSECURE_HTTP") {
            anyhow::bail!(
                "SKYDIVE_LLM_BASE_URL {base_url} is plain HTTP to another host: use https, an SSH tunnel \
                 to 127.0.0.1, or set SKYDIVE_ALLOW_INSECURE_HTTP=1 on a network you trust"
            );
        }
        let platform = match non_empty("SKYDIVE_PLATFORM") {
            Some(v) => Platform::parse(&v)
                .ok_or_else(|| anyhow::anyhow!("SKYDIVE_PLATFORM must be macos or windows, got {v:?}"))?,
            None => d.platform,
        };
        let prompt_extra = match non_empty("SKYDIVE_PROMPT_EXTRA_FILE") {
            Some(p) => {
                let p = p.trim();
                let text = read(p).map_err(|e| anyhow::anyhow!("SKYDIVE_PROMPT_EXTRA_FILE {p}: {e}"))?;
                if text.len() > MAX_PROMPT_EXTRA_BYTES {
                    anyhow::bail!("SKYDIVE_PROMPT_EXTRA_FILE {p} is larger than {MAX_PROMPT_EXTRA_BYTES} bytes");
                }
                // Normalise line ends so the same file gives the same prefix on every OS.
                text.replace("\r\n", "\n").trim_start_matches('\u{feff}').trim().to_string()
            }
            None => String::new(),
        };
        let extra_risky_words = match non_empty("SKYDIVE_RISKY_WORDS_FILE") {
            Some(p) => {
                let p = p.trim();
                let text = read(p).map_err(|e| anyhow::anyhow!("SKYDIVE_RISKY_WORDS_FILE {p}: {e}"))?;
                parse_word_list(&text)
            }
            None => Vec::new(),
        };
        Ok(Config {
            base_url,
            api_key,
            model: non_empty("SKYDIVE_LLM_MODEL").unwrap_or(d.model),
            api,
            // Set-but-empty means "omit the field" (server default).
            reasoning_effort: get("SKYDIVE_REASONING_EFFORT")
                .map(|s| s.trim().to_string())
                .unwrap_or(d.reasoning_effort),
            allow_han: flag("SKYDIVE_ALLOW_HAN"),
            max_tokens: num("SKYDIVE_MAX_TOKENS", d.max_tokens)?.clamp(1, 65536),
            max_steps: num("SKYDIVE_MAX_STEPS", d.max_steps)?.max(1),
            send_screenshot: flag("SKYDIVE_SEND_SCREENSHOT"),
            reobserve_after_nav: !matches!(
                get("SKYDIVE_REOBSERVE_AFTER_NAV").as_deref().map(str::trim),
                Some("0" | "false" | "no")
            ),
            memory_turns: num("SKYDIVE_MEMORY_TURNS", d.memory_turns as u32)? as usize,
            context_chars: (num("SKYDIVE_CONTEXT_CHARS", d.context_chars as u32)? as usize).max(4000),
            settle_max_ms: num("SKYDIVE_SETTLE_MAX_MS", d.settle_max_ms as u32)? as u64,
            platform,
            prompt_extra,
            extra_risky_words,
            ca_file: non_empty("SKYDIVE_CA_FILE").map(|s| s.trim().to_string()),
            no_proxy: flag("SKYDIVE_NO_PROXY"),
        })
    }
}

/// One entry per non-empty line, lower-cased; `#` starts a comment; duplicates dropped.
pub fn parse_word_list(text: &str) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    for line in text.trim_start_matches('\u{feff}').lines() {
        let w = line.split('#').next().unwrap_or("").trim().to_lowercase();
        if !w.is_empty() && !out.contains(&w) {
            out.push(w);
        }
    }
    out
}

/// `https://…`, or `http://` to 127.0.0.1 / localhost / [::1].
pub fn is_loopback_or_https(url: &str) -> bool {
    let u = url.trim().to_ascii_lowercase();
    if u.starts_with("https://") {
        return true;
    }
    let Some(rest) = u.strip_prefix("http://") else { return false };
    let host = rest.split(['/', '?', '#']).next().unwrap_or("");
    let host = host.rsplit_once('@').map_or(host, |(_, h)| h);
    let host = if host.starts_with('[') {
        host.split(']').next().map(|h| &h[1..]).unwrap_or("")
    } else {
        host.split(':').next().unwrap_or("")
    };
    matches!(host, "127.0.0.1" | "localhost" | "::1")
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;

    fn cfg(pairs: &[(&str, &str)]) -> anyhow::Result<Config> {
        let m: HashMap<String, String> = pairs
            .iter()
            .map(|(k, v)| (k.to_string(), v.to_string()))
            .collect();
        Config::from_lookup(|k| m.get(k).cloned())
    }

    #[test]
    fn defaults() {
        let c = cfg(&[]).unwrap();
        assert_eq!(c.base_url, DEFAULT_BASE_URL);
        assert_eq!(c.model, DEFAULT_MODEL);
        assert_eq!(c.api, ApiMode::OpenAi);
        assert_eq!(c.reasoning_effort, "low");
        assert_eq!(c.max_tokens, 1024);
        assert_eq!(c.max_steps, 20);
        assert!(!c.allow_han && !c.send_screenshot && c.api_key.is_none());
    }

    #[test]
    fn overrides_and_redaction() {
        let c = cfg(&[
            ("SKYDIVE_LLM_BASE_URL", "http://x/v1/"),
            ("SKYDIVE_LLM_API_KEY", "sk-secret"),
            ("SKYDIVE_LLM_API", "anthropic"),
            ("SKYDIVE_REASONING_EFFORT", ""),
            ("SKYDIVE_ALLOW_HAN", "1"),
            ("SKYDIVE_MAX_TOKENS", "999999"),
            ("SKYDIVE_ALLOW_INSECURE_HTTP", "1"),
        ])
        .unwrap();
        assert_eq!(c.base_url, "http://x/v1");
        assert_eq!(c.api, ApiMode::Anthropic);
        assert_eq!(c.reasoning_effort, "");
        assert!(c.allow_han);
        assert_eq!(c.max_tokens, 65536);
        assert!(!format!("{c:?}").contains("sk-secret"));
        assert!(cfg(&[("SKYDIVE_LLM_API", "gemini")]).is_err());
    }

    #[test]
    fn windows_profile_files() {
        let files: HashMap<&str, &str> = [
            ("/p/vcf.md", "\u{feff}# VCF\r\nuse NSX Manager\r\n"),
            ("/p/risky.txt", "# comment\nPower Off\n\n유지보수 모드 # vSphere\npower off\n"),
        ]
        .into_iter()
        .collect();
        let env: HashMap<&str, &str> = [
            ("SKYDIVE_PLATFORM", "Windows"),
            ("SKYDIVE_PROMPT_EXTRA_FILE", "/p/vcf.md"),
            ("SKYDIVE_RISKY_WORDS_FILE", "/p/risky.txt"),
            ("SKYDIVE_CA_FILE", "C:\\ca\\corp.pem"),
            ("SKYDIVE_NO_PROXY", "1"),
        ]
        .into_iter()
        .collect();
        let c = Config::from_lookup_with_files(
            |k| env.get(k).map(|v| v.to_string()),
            |p| files.get(p).map(|v| v.to_string()).ok_or_else(|| std::io::Error::other(p.to_string())),
        )
        .unwrap();
        assert_eq!(c.platform, Platform::Windows);
        assert_eq!(c.prompt_extra, "# VCF\nuse NSX Manager");
        assert_eq!(c.extra_risky_words, vec!["power off", "유지보수 모드"]);
        assert_eq!(c.ca_file.as_deref(), Some("C:\\ca\\corp.pem"));
        assert!(c.no_proxy);
        assert!(cfg(&[("SKYDIVE_PLATFORM", "beos")]).is_err());
        assert!(cfg(&[("SKYDIVE_PROMPT_EXTRA_FILE", "/missing")]).is_err(), "a named profile must load");
        assert_eq!(cfg(&[]).unwrap().platform, Platform::MacOs);
    }

    #[test]
    fn key_never_goes_over_plain_http_to_another_host() {
        let key = ("SKYDIVE_LLM_API_KEY", "k");
        assert!(cfg(&[("SKYDIVE_LLM_BASE_URL", "http://192.0.2.7:8000/v1"), key]).is_err());
        assert!(cfg(&[("SKYDIVE_LLM_BASE_URL", "http://localhost.evil.com/v1"), key]).is_err());
        assert!(cfg(&[("SKYDIVE_LLM_BASE_URL", "http://127.0.0.1@evil.com/v1"), key]).is_err());
        assert!(cfg(&[("SKYDIVE_LLM_BASE_URL", "http://127.0.0.1:30590/v1"), key]).is_ok());
        assert!(cfg(&[("SKYDIVE_LLM_BASE_URL", "http://[::1]:8000/v1"), key]).is_ok());
        assert!(cfg(&[("SKYDIVE_LLM_BASE_URL", "https://llm.example.com/v1"), key]).is_ok());
        assert!(cfg(&[("SKYDIVE_LLM_BASE_URL", "http://192.0.2.7:8000/v1")]).is_ok(), "no key, nothing to leak");
    }
}
