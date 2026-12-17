// Notices when the person clicks, scrolls or types while the agent acts, so the agent can step
// back (docs/LIVE.md §2.4). macOS only.
#if os(macOS)
import AppKit
import CoreGraphics
import SkydiveKit

/// Global monitor for real user input in other apps. Events this process posts itself (the
/// executor's clicks and keystrokes, tagged with `AXDesktop.syntheticEventTag`) are ignored.
/// Global monitors never see events aimed at this app, so using the HUD does not count.
///
/// Reports `"mouse"` (button down or scroll) or `"keyboard"` (key down), at most once per
/// `debounceMs`. Just moving the mouse is not a takeover: the agent has its own pointer
/// (`PointerMode.virtual`), so the user can move theirs while it works. Keyboard events need
/// Accessibility permission, which the app already holds to drive other apps.
///
/// Use from the main thread (NSEvent calls the handler there).
public final class InputMonitor {
    public let debounceMs: UInt64
    private let onActivity: (String) -> Void
    private var monitor: Any?
    private var lastReportMs: UInt64?

    public init(debounceMs: UInt64 = 500, onActivity: @escaping (String) -> Void) {
        self.debounceMs = debounceMs
        self.onActivity = onActivity
    }

    public var isRunning: Bool { monitor != nil }

    public func start() {
        guard monitor == nil else { return }
        monitor = NSEvent.addGlobalMonitorForEvents(
            matching: [.leftMouseDown, .rightMouseDown, .otherMouseDown, .scrollWheel, .keyDown]
        ) { [weak self] event in
            self?.handle(event)
        }
    }

    public func stop() {
        if let monitor { NSEvent.removeMonitor(monitor) }
        monitor = nil
    }

    deinit { stop() }

    private func handle(_ event: NSEvent) {
        if event.cgEvent?.getIntegerValueField(.eventSourceUserData) == AXDesktop.syntheticEventTag { return }
        report(event.type == .keyDown ? "keyboard" : "mouse")
    }

    private func report(_ kind: String) {
        let now = FrameDiffer.monotonicMs()
        if let last = lastReportMs, now - last < debounceMs { return }
        lastReportMs = now
        onActivity(kind)
    }
}
#endif
