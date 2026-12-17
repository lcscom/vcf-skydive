#if os(macOS)
import AppKit
import XCTest
@testable import SkydiveMac

final class VirtualMouseTests: XCTestCase {
    /// The private CoreGraphics call the agent's pointer needs is present on this macOS; without
    /// it clicks fall back to moving the real cursor.
    func testWindowLocationCallIsAvailable() {
        XCTAssertTrue(VirtualMouse.available)
    }

    @MainActor
    func testAgentCursorTipLandsOnThePoint() throws {
        let primary = try XCTUnwrap(NSScreen.screens.first).frame
        let tip = CGPoint(x: 300, y: 200) // top-left origin, like AX and CGEvent
        let origin = AgentCursor.windowOrigin(forTip: tip)
        // The window is 72 pt square with the tip at its center; AppKit's y grows upwards.
        XCTAssertEqual(origin.x + 36, 300, accuracy: 0.001)
        XCTAssertEqual(primary.height - (origin.y + 36), 200, accuracy: 0.001)
    }

    func testPointerModeDefaultsToVirtual() {
        XCTAssertEqual(AXDesktop().pointerMode, .virtual)
        XCTAssertEqual(AXDesktop(pointerMode: .system).pointerMode, .system)
    }
}
#endif
