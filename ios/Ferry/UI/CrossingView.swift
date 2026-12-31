import SwiftUI

enum LinkKind { case none, cable, wifi }

/// The picture at the top: a phone and a PC on two quays with a small ferry between them.
/// A cable lies under the water when the USB cable is in use, waves of signal show Wi-Fi,
/// and the ferry's position is the progress of the running transfer.
/// windows/Ferry.App/CrossingView.cs draws the same scene.
struct CrossingView: View {
    var kind: LinkKind
    var isMoving: Bool
    var toPhone: Bool
    var progress: Double

    @Environment(\.accessibilityReduceMotion) private var isStill
    @State private var boat = Boat()

    var body: some View {
        TimelineView(.animation(minimumInterval: isMoving ? nil : 1.0 / 30, paused: isStill)) { timeline in
            Canvas { context, size in
                let rest: Double = boat.position < 0.5 ? 0 : 1
                let goal: Double = isMoving ? (toPhone ? 1 - progress : progress) : rest
                let time = boat.sail(to: goal, at: timeline.date, jump: isStill)
                // Drawn for a wide window, shrunk to fit a phone.
                let scale = min(1, size.width / 580)
                context.scaleBy(x: scale, y: scale)
                CrossingScene(
                    w: size.width / scale, h: size.height / scale, time: time, boat: boat.position,
                    kind: kind, isMoving: isMoving, toPhone: toPhone, isStill: isStill
                ).draw(context)
            }
        }
        .accessibilityHidden(true) // The title next to it says the same.
    }
}

/// Where the ferry is. It eases towards its goal from frame to frame.
private final class Boat {
    private(set) var position = 0.0
    private let start = Date()
    private var last: Date?

    /// Returns the seconds since the picture appeared.
    func sail(to goal: Double, at now: Date, jump: Bool) -> Double {
        let passed = min(0.1, max(0, now.timeIntervalSince(last ?? now)))
        last = now
        position = jump ? goal : position + (goal - position) * (1 - exp(-passed * 2.5))
        return now.timeIntervalSince(start)
    }
}

private struct CrossingScene {
    let w: Double
    let h: Double
    let time: Double
    let boat: Double
    let kind: LinkKind
    let isMoving: Bool
    let toPhone: Bool
    let isStill: Bool

    // Widths of the quays, and the height of the water.
    private static let left = 100.0, right = 176.0, depth = 56.0

    private static let skyTop = Color(hex: 0x0A2F3C), skyBottom = Color(hex: 0x17707E), glow = Color(hex: 0xFFD6AA)
    private static let waveBack = Color(hex: 0x1F8793), waveMid = Color(hex: 0x176F7D).opacity(0.85), waveFront = Color(hex: 0x0E5563).opacity(0.9)
    private static let quay = Color(hex: 0x08242E), quayEdge = Color(hex: 0x3FA3AE), body = Color(hex: 0x0B2B37), screen = Color(hex: 0x123F4D)
    private static let white = Color(hex: 0xF6FBFB), coral = Color(hex: 0xF2643A), coralDark = Color(hex: 0xCF4B25)
    private static let sand = Color(hex: 0xF8DDA8), mint = Color(hex: 0x9ADBD6), teal = Color(hex: 0x2F9BA6)
    private static let cargo = [sand, mint, white, coral, teal]

    private static let hull = Path { path in
        path.move(to: CGPoint(x: -44, y: -10))
        path.addLine(to: CGPoint(x: 46, y: -10))
        path.addCurve(to: CGPoint(x: 26, y: 10), control1: CGPoint(x: 41, y: 4), control2: CGPoint(x: 35, y: 10))
        path.addLine(to: CGPoint(x: -32, y: 10))
        path.addCurve(to: CGPoint(x: -44, y: -10), control1: CGPoint(x: -39, y: 10), control2: CGPoint(x: -43, y: 2))
        path.closeSubpath()
    }

    private var water: Double { h - Self.depth }
    private var phoneX: Double { Self.left / 2 }
    private var pcX: Double { w - Self.right / 2 }

    func draw(_ context: GraphicsContext) {
        let all = Path(CGRect(x: 0, y: 0, width: w, height: h))
        context.fill(all, with: .linearGradient(Gradient(colors: [Self.skyTop, Self.skyBottom]), startPoint: .zero, endPoint: CGPoint(x: 0, y: h)))
        let light = Gradient(colors: [Self.glow.opacity(0.27), Self.glow.opacity(0)])
        context.fill(all, with: .radialGradient(light, center: CGPoint(x: w / 2, y: water + 10), startRadius: 0, endRadius: w * 0.34))

        context.fill(wave(top: water, amplitude: 5, length: 230, speed: 0.07, phase: 0), with: .color(Self.waveBack))
        drawQuays(context)
        if kind == .cable { drawCable(context) } else if kind == .none { drawRoute(context) }
        drawBoat(context)

        var sea = context
        sea.clip(to: Path(CGRect(x: Self.left, y: 0, width: max(0, w - Self.left - Self.right), height: h)))
        sea.fill(wave(top: water + 12, amplitude: 4, length: 180, speed: -0.09, phase: 1.3), with: .color(Self.waveMid))
        sea.fill(wave(top: water + 27, amplitude: 4, length: 260, speed: 0.11, phase: 2.1), with: .color(Self.waveFront))
        if kind == .cable { drawSubmerged(context) }

        drawPhone(context, ground: water - 4)
        drawPC(context, ground: water - 4)
        if kind == .wifi {
            drawSignal(context, x: phoneX + 36, y: water - 88, toRight: true)
            drawSignal(context, x: pcX - 80, y: water - 88, toRight: false)
        }
    }

    private func swell(_ x: Double, _ amplitude: Double, _ length: Double, _ speed: Double, _ phase: Double) -> Double {
        let turn = 2 * Double.pi
        let long = sin((x / length + time * speed) * turn + phase)
        let short = sin((x / length * 2.3 - time * speed) * turn)
        return amplitude * (long + 0.4 * short)
    }

    /// How high the water stands at the back, where the ferry sails.
    private func surface(_ x: Double) -> Double { swell(x, 5, 230, 0.07, 0) }

    private func wave(top: Double, amplitude: Double, length: Double, speed: Double, phase: Double) -> Path {
        var path = Path()
        path.move(to: CGPoint(x: 0, y: h))
        for x in stride(from: 0.0, through: w + 8, by: 8) {
            path.addLine(to: CGPoint(x: x, y: top + swell(x, amplitude, length, speed, phase)))
        }
        path.addLine(to: CGPoint(x: w + 8, y: h))
        path.closeSubpath()
        return path
    }

    private func drawQuays(_ c: GraphicsContext) {
        c.box(Self.quay, -20, water - 4, Self.left + 20, h, round: 10)
        c.box(Self.quay, w - Self.right, water - 4, Self.right + 20, h, round: 10)
        c.line(Self.quayEdge, 2, from: CGPoint(x: 0, y: water - 4), to: CGPoint(x: Self.left - 10, y: water - 4))
        c.line(Self.quayEdge, 2, from: CGPoint(x: w - Self.right + 10, y: water - 4), to: CGPoint(x: w, y: water - 4))
    }

    private func drawCable(_ c: GraphicsContext) {
        let l = Self.left, r = w - Self.right
        var path = Path()
        path.move(to: CGPoint(x: phoneX + 28, y: water - 14))
        path.addCurve(to: CGPoint(x: l + 8, y: water + 6), control1: CGPoint(x: l - 6, y: water - 14), control2: CGPoint(x: l + 2, y: water - 14))
        path.addCurve(to: CGPoint(x: l + 80, y: water + 34), control1: CGPoint(x: l + 22, y: water + 34), control2: CGPoint(x: l + 50, y: water + 34))
        path.addLine(to: CGPoint(x: r - 80, y: water + 34))
        path.addCurve(to: CGPoint(x: r - 8, y: water + 6), control1: CGPoint(x: r - 50, y: water + 34), control2: CGPoint(x: r - 22, y: water + 34))
        path.addCurve(to: CGPoint(x: pcX - 34, y: water - 10), control1: CGPoint(x: r + 6, y: water - 20), control2: CGPoint(x: pcX - 60, y: water - 10))
        c.stroke(path, with: .color(Self.white), style: StrokeStyle(lineWidth: 3, lineCap: .round))
        c.box(Self.white, phoneX + 26, water - 19, 12, 10, round: 2)
    }

    private func drawSubmerged(_ c: GraphicsContext) {
        let from = Self.left + 60, span = w - Self.left - Self.right - 120
        c.line(Self.white.opacity(0.4), 3, from: CGPoint(x: from + 10, y: water + 34), to: CGPoint(x: from + span - 10, y: water + 34))
        guard isMoving, !isStill else { return }
        // Little packets run along the cable while something is being copied.
        for i in 0..<6 {
            let at = (time * 0.35 + Double(i) / 6).truncatingRemainder(dividingBy: 1)
            let x = from + span * (toPhone ? 1 - at : at)
            c.box(Self.cargo[i % 3].opacity(sin(at * .pi)), x - 6, water + 30, 12, 8, round: 3)
        }
    }

    private func drawRoute(_ c: GraphicsContext) {
        for x in stride(from: Self.left + 24, to: w - Self.right - 16, by: 18) {
            c.dot(Self.white.opacity(0.35), x, water + 8 + surface(x), 1.7)
        }
    }

    private func drawSignal(_ c: GraphicsContext, x: Double, y: Double, toRight: Bool) {
        for i in 0..<3 {
            let strength = isStill ? 0.8 : 0.3 + 0.7 * max(0, sin(time * 3 - Double(i) * 0.9))
            let middle = toRight ? 0.0 : 180.0
            var arc = Path()
            arc.addArc(center: CGPoint(x: x, y: y), radius: 10 + CGFloat(i) * 9, startAngle: .degrees(middle - 45), endAngle: .degrees(middle + 45), clockwise: false)
            c.stroke(arc, with: .color(Self.white.opacity(strength)), style: StrokeStyle(lineWidth: 3, lineCap: .round))
        }
    }

    private func drawBoat(_ context: GraphicsContext) {
        let from = Self.left + 56, to = w - Self.right - 56
        let x = from + (to - from) * boat
        let isFacingLeft = isMoving ? toPhone : boat > 0.5
        var c = context
        c.translateBy(x: x, y: water + 4 + surface(x))
        c.rotate(by: .degrees((surface(x + 20) - surface(x - 20)) * 0.8))
        c.scaleBy(x: isFacingLeft ? -1 : 1, y: 1)

        if isMoving, !isStill {
            for i in 0..<3 {
                let age = (time * 0.6 + Double(i) / 3).truncatingRemainder(dividingBy: 1)
                c.dot(Self.white.opacity(0.35 * (1 - age)), 2 - age * 26, -40 - age * 16, 3 + age * 5)
            }
        }
        c.box(Self.teal, -2, -36, 8, 26, round: 2)
        c.box(Self.white, -2, -31, 8, 4)
        c.box(Self.white, 9, -26, 26, 17, round: 3)
        c.box(Self.white, 16, -34, 14, 11, round: 3)
        c.box(Self.body, 20, -31, 8, 4)
        for i in 0..<3 { c.dot(Self.body, 15 + Double(i) * 7, -17, 2) }
        if isMoving {
            for i in 0..<5 {
                let row = Double(i / 3), column = Double(i % 3)
                c.box(Self.cargo[(i + 1) % 3], -38 + column * 12 + row * 6, -21 - row * 12, 11, 11, round: 2)
            }
        }
        c.fill(Self.hull, with: .color(Self.coral))
        c.box(Self.coralDark, -42, -3, 84, 3)
    }

    private func drawPhone(_ c: GraphicsContext, ground: Double) {
        let x = phoneX - 28, y = ground - 112
        c.box(Self.body, x, y, 56, 112, round: 13, outline: Self.white)
        c.box(Self.screen, x + 5, y + 5, 46, 102, round: 8)
        let strength = kind == .none ? 0.35 : 1
        for i in 0..<15 {
            c.box(Self.cargo[(i * 7 + i / 4) % 5].opacity(strength), x + 8 + Double(i % 3) * 14, y + 20 + Double(i / 3) * 14, 12, 12, round: 2.5)
        }
        c.box(Self.body, x + 20, y + 9, 16, 5, round: 2.5)
        c.box(Self.white, x + 19, y + 102, 18, 2, round: 1)
    }

    private func drawPC(_ c: GraphicsContext, ground: Double) {
        c.box(Self.white, pcX - 9, ground - 20, 18, 18)
        c.box(Self.white, pcX - 32, ground - 5, 64, 5, round: 2)
        let x = pcX - 72, y = ground - 112
        c.box(Self.body, x, y, 144, 94, round: 9, outline: Self.white)
        c.box(Self.screen, x + 6, y + 6, 132, 82, round: 5)
        c.box(Self.teal, x + 6, y + 6, 132, 10, round: 4)
        let strength = kind == .none ? 0.35 : 1
        for i in 0..<12 {
            c.box(Self.cargo[(i * 3 + i / 5) % 5].opacity(strength), x + 15 + Double(i % 6) * 20, y + 26 + Double(i / 6) * 28, 15, 20, round: 2.5)
        }
    }
}

private extension GraphicsContext {
    func box(_ color: Color, _ x: Double, _ y: Double, _ width: Double, _ height: Double, round: Double = 0, outline: Color? = nil) {
        let path = Path(roundedRect: CGRect(x: x, y: y, width: width, height: height), cornerRadius: round)
        fill(path, with: .color(color))
        if let outline { stroke(path, with: .color(outline), lineWidth: 2) }
    }

    func dot(_ color: Color, _ x: Double, _ y: Double, _ radius: Double) {
        fill(Path(ellipseIn: CGRect(x: x - radius, y: y - radius, width: radius * 2, height: radius * 2)), with: .color(color))
    }

    func line(_ color: Color, _ width: Double, from: CGPoint, to: CGPoint) {
        var path = Path()
        path.move(to: from)
        path.addLine(to: to)
        stroke(path, with: .color(color), style: StrokeStyle(lineWidth: width, lineCap: .round))
    }
}
