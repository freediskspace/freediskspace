import DiskMapCore
import SwiftUI

// The 2026 redesign (dist/ux-boards/app2): white pages, a paper sidebar,
// hairline cards, one violet, and violet hatching for "can be freed".

extension DiskMapTheme {
    /// The page behind cards (the window's main area).
    static let page = adaptive(light: (255, 255, 255), dark: (14, 14, 16))
    /// The sidebar and secondary columns (receipt column, inspector rail).
    static let sidebar = adaptive(light: (252, 252, 251), dark: (11, 11, 12))
    /// A card on the page.
    static let card = adaptive(light: (255, 255, 255), dark: (20, 20, 23))
    /// Selected nav row, filled rows, quiet wells.
    static let soft = adaptive(light: (244, 244, 241), dark: (30, 30, 34))
    /// The selected segment of a segmented switch: lifts off `soft` in both appearances.
    static let segmentOn = adaptive(light: (255, 255, 255), dark: (52, 52, 58))
    /// The dark "You can free" panel. Stays dark in both appearances.
    static let night = adaptive(light: (16, 17, 19), dark: (28, 28, 33))
    /// Violet on the dark panel and in dark mode figures.
    static let accentBright = adaptive(light: (155, 138, 240), dark: (170, 156, 245))
    /// Text on accent fills.
    static let onAccent = Color.white
    /// Small text on a violet map tile: white is too faint on the lighter violet of dark mode.
    static let onLitTile = adaptive(light: (255, 255, 255), dark: (23, 19, 47))
    /// The deep violet used for "rebuilds" text on light hatching.
    static let accentDeep = adaptive(light: (91, 72, 184), dark: (180, 168, 248))
    /// The pale violet behind hatching and selected table rows.
    static let accentWash = adaptive(light: (243, 240, 253), dark: (36, 32, 58))
}

extension DiskMapType {
    /// The hero figure on Overview ("148 GB"); sized by the caller's width class.
    static func hero(_ size: CGFloat) -> Font { .system(size: size * scale, weight: .semibold).monospacedDigit() }
    /// Page titles ("Choose what to free").
    static var pageTitle: Font { .system(size: 26 * scale, weight: .semibold) }
    /// Card titles ("Biggest places").
    static var cardTitle: Font { .system(size: 14 * scale, weight: .semibold) }
}

/// Window width classes the boards were drawn for: 13" Air, 14" Pro, a large display.
enum WidthClass: Equatable {
    case compact, regular, wide
    init(_ width: CGFloat) {
        self = width < 1_400 ? .compact : width < 1_700 ? .regular : .wide
    }
    var pagePadding: CGFloat { self == .compact ? 18 : self == .regular ? 24 : 28 }
    var gap: CGFloat { self == .compact ? 12 : self == .regular ? 16 : 18 }
}

private struct WidthClassKey: EnvironmentKey { static let defaultValue: WidthClass = .regular }
extension EnvironmentValues {
    /// Set by the shell from the window width.
    var widthClass: WidthClass {
        get { self[WidthClassKey.self] }
        set { self[WidthClassKey.self] = newValue }
    }
}

/// Violet diagonal stripes: the one mark for "can be freed / rebuilds by itself".
struct Hatch: View {
    var stripe: Color = DiskMapTheme.accent
    var ground: Color = DiskMapTheme.accentWash
    var spacing: CGFloat = 7
    var width: CGFloat = 3
    var body: some View {
        Canvas { ctx, size in
            ctx.fill(Path(CGRect(origin: .zero, size: size)), with: .color(ground))
            var path = Path()
            var x = -size.height
            while x < size.width + size.height {
                path.move(to: CGPoint(x: x, y: size.height))
                path.addLine(to: CGPoint(x: x + size.height, y: 0))
                x += spacing
            }
            ctx.stroke(path, with: .color(stripe), lineWidth: width)
        }
        .accessibilityHidden(true)
    }
}

/// Faint vertical stripes for free space in a bar.
struct FreeStripes: View {
    var body: some View {
        Canvas { ctx, size in
            ctx.fill(Path(CGRect(origin: .zero, size: size)), with: .color(DiskMapTheme.card))
            var x: CGFloat = 0
            while x < size.width {
                ctx.fill(Path(CGRect(x: x, y: 0, width: 2, height: size.height)), with: .color(DiskMapTheme.line.opacity(0.9)))
                x += 6
            }
        }
        .overlay(Rectangle().stroke(DiskMapTheme.line, lineWidth: 1))
        .accessibilityHidden(true)
    }
}

/// The 24 pt grid some boards show faintly behind a surface.
struct BoardGrid: View {
    var tint: Color = DiskMapTheme.ink.opacity(0.045)
    var step: CGFloat = 24
    var body: some View {
        Canvas { ctx, size in
            var p = Path()
            var x: CGFloat = 0
            while x <= size.width { p.move(to: CGPoint(x: x, y: 0)); p.addLine(to: CGPoint(x: x, y: size.height)); x += step }
            var y: CGFloat = 0
            while y <= size.height { p.move(to: CGPoint(x: 0, y: y)); p.addLine(to: CGPoint(x: size.width, y: y)); y += step }
            ctx.stroke(p, with: .color(tint), lineWidth: 1)
        }
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }
}

/// A hairline card on the page.
struct BoardCard<Content: View>: View {
    var padding: CGFloat? = nil
    @ViewBuilder var content: Content
    var body: some View {
        content
            .padding(padding ?? 0)
            .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(DiskMapTheme.card))
            .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).stroke(DiskMapTheme.line, lineWidth: 1))
            .clipShape(RoundedRectangle(cornerRadius: 12, style: .continuous))
    }
}

/// A card header: title, optional detail, trailing content.
struct BoardCardHeader<Trailing: View>: View {
    var title: String
    @ViewBuilder var trailing: Trailing
    var body: some View {
        HStack(spacing: 10) {
            Text(title).font(DiskMapType.cardTitle).foregroundStyle(DiskMapTheme.ink)
            Spacer(minLength: 8)
            trailing
        }
        .padding(.horizontal, 16)
        .frame(height: 44)
        .overlay(alignment: .bottom) { Rectangle().fill(DiskMapTheme.line).frame(height: 1) }
    }
}

extension BoardCardHeader where Trailing == EmptyView {
    init(title: String) { self.title = title; self.trailing = EmptyView() }
}

/// Filled violet: the one "go" action on a screen.
struct AccentButtonStyle: ButtonStyle {
    var large = false
    var fullWidth = false
    /// The boards' hard ink offset shadow, for the single biggest action.
    var hard = false
    @Environment(\.isEnabled) private var isEnabled
    func makeBody(configuration: Configuration) -> some View {
        // Plain lets keep this cheap to type-check (CI's compiler timed out on
        // long view expressions).
        let shape = RoundedRectangle(cornerRadius: 8, style: .continuous)
        let fillOpacity: Double = !isEnabled ? 0.4 : configuration.isPressed ? 0.85 : 1
        let font: Font = large ? .system(size: DiskMapType.scaled(14), weight: .semibold) : DiskMapType.bodyEmphasis
        let height: CGFloat = large ? 40 : DiskMapMetric.controlHeight
        let pressOffset: CGFloat = configuration.isPressed && hard ? 2 : 0
        let outline = shape.stroke(Color.black, lineWidth: hard ? 1 : 0)
        // Black, not ink: ink turns white in dark mode and the shadow would glow.
        let shadow = shape.fill(Color.black.opacity(hard ? 1 : 0)).offset(x: 3, y: 3)
        return configuration.label
            .font(font)
            .lineLimit(1)
            .frame(maxWidth: fullWidth ? .infinity : nil)
            .padding(.horizontal, large ? 18 : 12)
            .frame(height: height)
            .foregroundStyle(DiskMapTheme.onAccent)
            .background(shape.fill(DiskMapTheme.accent.opacity(fillOpacity)).overlay(outline).background(shadow))
            .offset(x: pressOffset, y: pressOffset)
            .contentShape(Rectangle())
    }
}

/// A small mono tag ("REBUILDS", "SPOTIFY IS OPEN", "KEPT").
struct BoardTag: View {
    enum Tone { case neutral, accent, ink }
    var text: String
    var tone: Tone = .neutral
    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 5, style: .continuous)
        let ink: Color
        let fill: Color
        let stroke: Color
        switch tone {
        case .accent: ink = DiskMapTheme.accentDeep; fill = DiskMapTheme.accentWash; stroke = DiskMapTheme.accent.opacity(0.35)
        case .ink: ink = DiskMapTheme.onInk; fill = DiskMapTheme.ink; stroke = .clear
        case .neutral: ink = DiskMapTheme.ink2; fill = .clear; stroke = DiskMapTheme.line
        }
        return Text(text.uppercased())
            .font(.system(size: DiskMapType.scaled(10), weight: .medium, design: .monospaced))
            .tracking(0.2)
            .lineLimit(1)
            .padding(.horizontal, 6)
            .frame(height: 18)
            .foregroundStyle(ink)
            .background(shape.fill(fill).overlay(shape.stroke(stroke, lineWidth: 1)))
            .fixedSize()
    }
}

/// A one-line notice with a violet rule on its leading edge.
struct BoardBanner: View {
    var title: String
    var detail: String
    var actionTitle: String?
    var action: () -> Void = {}
    var onDismiss: (() -> Void)?
    var body: some View {
        HStack(spacing: 12) {
            Circle().fill(DiskMapTheme.accent).frame(width: 7, height: 7)
            (Text(title).font(DiskMapType.bodyEmphasis).foregroundColor(DiskMapTheme.ink)
             + Text("  " + detail).font(DiskMapType.body).foregroundColor(DiskMapTheme.ink2))
                .lineLimit(1)
                .truncationMode(.tail)
            Spacer(minLength: 8)
            if let actionTitle {
                Button(actionTitle, action: action).buttonStyle(SecondaryButtonStyle())
            }
            if let onDismiss {
                Button(action: onDismiss) { Image(systemName: "xmark") }
                    .buttonStyle(IconButtonStyle(size: 24))
                    .accessibilityLabel("Dismiss")
            }
        }
        .padding(.leading, 14)
        .padding(.trailing, 10)
        .frame(minHeight: 44)
        .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(DiskMapTheme.card))
        .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(DiskMapTheme.line, lineWidth: 1))
        .overlay(alignment: .leading) {
            UnevenRoundedRectangle(topLeadingRadius: 10, bottomLeadingRadius: 10)
                .fill(DiskMapTheme.accent).frame(width: 3)
        }
        .accessibilityElement(children: .contain)
    }
}

/// Square line icon tile used beside list items ("Ready to free").
struct IconTile: View {
    var systemName: String
    var size: CGFloat = 34
    var body: some View {
        Image(systemName: systemName)
            .font(.system(size: DiskMapType.scaled(14), weight: .regular))
            .foregroundStyle(DiskMapTheme.ink)
            .frame(width: size, height: size)
            .background(RoundedRectangle(cornerRadius: 9, style: .continuous).fill(DiskMapTheme.card))
            .overlay(RoundedRectangle(cornerRadius: 9, style: .continuous).stroke(DiskMapTheme.line, lineWidth: 1))
            .accessibilityHidden(true)
    }
}

/// Relative time for the page bar ("2 minutes ago").
enum RelativeTime {
    static func string(since date: Date, now: Date = Date()) -> String {
        let s = max(0, now.timeIntervalSince(date))
        if s < 45 { return "just now" }
        if s < 90 { return "a minute ago" }
        if s < 3_600 { return "\(Int((s / 60).rounded())) minutes ago" }
        if s < 5_400 { return "an hour ago" }
        if s < 86_400 { return "\(Int((s / 3_600).rounded())) hours ago" }
        let days = Int((s / 86_400).rounded())
        return days == 1 ? "yesterday" : "\(days) days ago"
    }
}

/// A small segmented switch ("Map | Rings | List", "Folders | Files").
struct SegmentSwitch: View {
    struct Item: Identifiable {
        var title: String
        var isOn: Bool
        var action: () -> Void
        var id: String { title }
    }
    var items: [Item]
    var body: some View {
        HStack(spacing: 2) {
            ForEach(items) { item in
                Button(action: item.action) {
                    Text(item.title)
                        .font(DiskMapType.bodyEmphasis)
                        .lineLimit(1)
                        .foregroundStyle(item.isOn ? DiskMapTheme.ink : DiskMapTheme.ink2)
                        .padding(.horizontal, 11)
                        .frame(height: 24)
                        .background(RoundedRectangle(cornerRadius: 6, style: .continuous).fill(item.isOn ? DiskMapTheme.segmentOn : .clear)
                            .shadow(color: .black.opacity(item.isOn ? 0.06 : 0), radius: 1, y: 1))
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(item.isOn ? .isSelected : [])
            }
        }
        .padding(2)
        .fixedSize()
        .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(DiskMapTheme.soft))
        .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).stroke(DiskMapTheme.line, lineWidth: 1))
    }
}

/// "Extra copies ········ 23": a label, a dotted leader, a value.
struct LeaderRow: View {
    var label: String
    var value: String
    var emphasis = false
    var accentValue = false
    var faint = false
    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text(label)
                .font(emphasis ? .system(size: DiskMapType.scaled(16), weight: .semibold) : DiskMapType.body)
                .foregroundStyle(faint ? DiskMapTheme.ink3 : DiskMapTheme.ink)
                .lineLimit(1)
                .fixedSize()
            LeaderLine()
            Text(value)
                .font(emphasis ? .system(size: DiskMapType.scaled(18), weight: .medium, design: .monospaced) : DiskMapType.figure)
                .foregroundStyle(accentValue ? DiskMapTheme.accent : faint ? DiskMapTheme.ink3 : DiskMapTheme.ink)
                .lineLimit(1)
                .fixedSize()
        }
        .accessibilityElement(children: .combine)
    }
}

struct LeaderLine: View {
    var body: some View {
        GeometryReader { geo in
            Path { p in
                p.move(to: CGPoint(x: 0, y: geo.size.height / 2))
                p.addLine(to: CGPoint(x: geo.size.width, y: geo.size.height / 2))
            }
            .stroke(DiskMapTheme.ink3.opacity(0.6), style: StrokeStyle(lineWidth: 1, dash: [1, 3]))
        }
        .frame(height: 2)
        .frame(minWidth: 12)
        .accessibilityHidden(true)
    }
}

/// Tightly kerned display text. SwiftUI applies kerning after the last glyph
/// too, which narrows the frame past the glyph's edge and clips it (the "B"
/// of "112 GB" lost its right side). Kern every character but the last.
func tightText(_ string: String, kerning: CGFloat) -> Text {
    guard let last = string.last else { return Text(verbatim: "") }
    return Text(verbatim: String(string.dropLast())).kerning(kerning) + Text(verbatim: String(last))
}
