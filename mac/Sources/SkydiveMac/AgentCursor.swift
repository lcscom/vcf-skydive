// The agent's on-screen cursor: shows where the agent clicks and scrolls, apart from the user's
// own pointer. Click-through and excluded from the screen watcher (it is one of this app's
// windows). macOS only.
#if os(macOS)
import AppKit
import QuartzCore

@MainActor
public final class AgentCursor {
    /// Window side in points; the pointer's tip sits at the center.
    private static let side: CGFloat = 72
    private static let glide: TimeInterval = 0.18
    private static let idleHide: TimeInterval = 2.5

    private var panel: NSPanel?
    private var ring: CAShapeLayer?
    private var hideWork: DispatchWorkItem?
    private var glideTimer: Timer?
    private var visible = false

    public init() {}

    /// Moves the agent cursor to `event`'s point (screen points, top-left origin) and pulses.
    public func show(_ event: PointerEvent) {
        let p: CGPoint
        let strong: Bool
        switch event {
        case .click(let q): p = q; strong = true
        case .scroll(let q): p = q; strong = false
        }
        let panel = self.panel ?? makePanel()
        let origin = Self.windowOrigin(forTip: p)
        let wasVisible = visible
        if wasVisible {
            panel.alphaValue = 1
            glide(panel, to: origin)
        } else {
            panel.setFrameOrigin(origin)
            panel.alphaValue = 1
            panel.orderFrontRegardless()
            visible = true
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + (wasVisible ? Self.glide : 0)) { [weak self] in
            self?.pulse(strong: strong)
        }
        scheduleHide()
    }

    /// Moves the panel to `target` over `glide` seconds (ease in-out), frame by frame: window
    /// frame animations through `animator()` need a full AppKit event loop, this does not.
    private func glide(_ panel: NSPanel, to target: CGPoint) {
        glideTimer?.invalidate()
        let start = panel.frame.origin
        let began = CACurrentMediaTime()
        let timer = Timer(timeInterval: 1.0 / 60, repeats: true) { [weak self, weak panel] t in
            MainActor.assumeIsolated {
                guard let panel else { t.invalidate(); return }
                let f = min(1, (CACurrentMediaTime() - began) / Self.glide)
                let e = f < 0.5 ? 2 * f * f : 1 - pow(-2 * f + 2, 2) / 2
                panel.setFrameOrigin(CGPoint(x: start.x + (target.x - start.x) * e, y: start.y + (target.y - start.y) * e))
                if f >= 1 { t.invalidate(); self?.glideTimer = nil }
            }
        }
        RunLoop.main.add(timer, forMode: .common)
        glideTimer = timer
    }

    /// Hides the cursor now (the agent stopped).
    public func hide() {
        hideWork?.cancel()
        glideTimer?.invalidate()
        panel?.orderOut(nil)
        visible = false
    }

    private func scheduleHide() {
        hideWork?.cancel()
        let work = DispatchWorkItem { [weak self] in
            guard let self, let panel = self.panel else { return }
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.3
                panel.animator().alphaValue = 0
            }
            // Ordered out after the fade whether or not the fade ran; a newer `show` cancels this.
            let out = DispatchWorkItem { [weak self] in
                self?.panel?.orderOut(nil)
                self?.visible = false
            }
            self.hideWork = out
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.35, execute: out)
        }
        hideWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.idleHide, execute: work)
    }

    private func pulse(strong: Bool) {
        guard let ring else { return }
        let scale = CABasicAnimation(keyPath: "transform.scale")
        scale.fromValue = 0.25
        scale.toValue = strong ? 1.0 : 0.6
        let fade = CABasicAnimation(keyPath: "opacity")
        fade.fromValue = 0.9
        fade.toValue = 0
        let group = CAAnimationGroup()
        group.animations = [scale, fade]
        group.duration = 0.45
        group.timingFunction = CAMediaTimingFunction(name: .easeOut)
        ring.add(group, forKey: "pulse")
    }

    /// Bottom-left window origin (AppKit, primary-screen based) that puts the tip at `p`.
    static func windowOrigin(forTip p: CGPoint) -> CGPoint {
        let primaryHeight = NSScreen.screens.first?.frame.height ?? 0
        return CGPoint(x: p.x - side / 2, y: (primaryHeight - p.y) - side / 2)
    }

    private func makePanel() -> NSPanel {
        let s = Self.side
        let panel = NSPanel(contentRect: NSRect(x: 0, y: 0, width: s, height: s),
                            styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.ignoresMouseEvents = true
        panel.level = .screenSaver
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        panel.isReleasedWhenClosed = false
        panel.hidesOnDeactivate = false

        let view = NSView(frame: NSRect(x: 0, y: 0, width: s, height: s))
        view.wantsLayer = true
        let tip = CGPoint(x: s / 2, y: s / 2)
        let accent = NSColor.systemPurple.cgColor

        let ring = CAShapeLayer()
        let r: CGFloat = 26
        ring.frame = CGRect(x: tip.x - r, y: tip.y - r, width: 2 * r, height: 2 * r)
        ring.path = CGPath(ellipseIn: CGRect(x: 0, y: 0, width: 2 * r, height: 2 * r), transform: nil)
        ring.fillColor = NSColor.systemPurple.withAlphaComponent(0.18).cgColor
        ring.strokeColor = accent
        ring.lineWidth = 2
        ring.opacity = 0
        view.layer?.addSublayer(ring)

        // A classic arrow pointer, tip at the center, pointing up-left (layer y grows upwards).
        let arrow = CGMutablePath()
        let pts: [(CGFloat, CGFloat)] = [(0, 0), (0, -21), (5, -16.5), (8.5, -24.5), (12, -23), (8.7, -15.2), (15, -15.2)]
        arrow.move(to: CGPoint(x: tip.x + pts[0].0, y: tip.y + pts[0].1))
        for (x, y) in pts.dropFirst() { arrow.addLine(to: CGPoint(x: tip.x + x, y: tip.y + y)) }
        arrow.closeSubpath()
        let shape = CAShapeLayer()
        shape.path = arrow
        shape.fillColor = accent
        shape.strokeColor = NSColor.white.cgColor
        shape.lineWidth = 1.5
        shape.lineJoin = .round
        shape.shadowColor = NSColor.black.cgColor
        shape.shadowOpacity = 0.35
        shape.shadowRadius = 2
        shape.shadowOffset = CGSize(width: 0, height: -1)
        view.layer?.addSublayer(shape)

        panel.contentView = view
        self.panel = panel
        self.ring = ring
        return panel
    }
}
#endif
