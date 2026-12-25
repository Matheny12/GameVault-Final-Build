import SwiftUI

enum GvTheme {
    static let bg = Color(red: 11/255, green: 16/255, blue: 32/255)
    static let card = Color(red: 20/255, green: 27/255, blue: 51/255)
    static let card2 = Color(red: 26/255, green: 34/255, blue: 64/255)
    static let line = Color(red: 42/255, green: 49/255, blue: 80/255)
    static let text = Color(red: 236/255, green: 240/255, blue: 255/255)
    static let muted = Color(red: 152/255, green: 164/255, blue: 201/255)
    static let accent = Color(red: 92/255, green: 124/255, blue: 250/255)
    static let green = Color(red: 52/255, green: 211/255, blue: 153/255)
    static let amber = Color(red: 251/255, green: 191/255, blue: 36/255)
    static let red = Color(red: 248/255, green: 113/255, blue: 113/255)
}

struct GvCard<Content: View>: View {
    let content: Content
    init(@ViewBuilder content: () -> Content) { self.content = content() }

    var body: some View {
        content
            .padding(14)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(GvTheme.card)
            .overlay(RoundedRectangle(cornerRadius: 12).stroke(GvTheme.line, lineWidth: 1))
            .cornerRadius(12)
    }
}

struct GvKpiCard: View {
    let title: String
    let value: String
    var highlight: Bool = false
    var valueColor: Color? = nil

    var body: some View {
        GvCard {
            VStack(alignment: .leading, spacing: 4) {
                Text(value)
                    .font(.system(size: 20, weight: .bold, design: .rounded))
                    .foregroundColor(valueColor ?? (highlight ? GvTheme.accent : .white))
                    .lineLimit(1)
                    .minimumScaleFactor(0.7)
                Text(title)
                    .font(.system(size: 11, weight: .medium))
                    .foregroundColor(GvTheme.muted)
                    .lineLimit(1)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }
}

struct GvBadge: View {
    let text: String
    var color: Color = GvTheme.accent

    var body: some View {
        Text(text)
            .font(.system(size: 11, weight: .bold))
            .foregroundColor(color)
            .padding(.horizontal, 8)
            .padding(.vertical, 3)
            .background(color.opacity(0.16))
            .overlay(Capsule().stroke(color.opacity(0.4), lineWidth: 1))
            .clipShape(Capsule())
    }
}

struct GvButtonStyle: ButtonStyle {
    var primary: Bool = false
    var destructive: Bool = false
    var fullWidth: Bool = false

    func makeBody(configuration: Configuration) -> some View {
        let fill: Color = destructive ? GvTheme.red : (primary ? GvTheme.accent : GvTheme.card2)
        let border: Color = destructive ? GvTheme.red : (primary ? GvTheme.accent : GvTheme.line)
        return configuration.label
            .font(.system(size: 13, weight: .bold))
            .foregroundColor(.white)
            .frame(maxWidth: fullWidth ? .infinity : nil)
            .padding(.horizontal, 14)
            .padding(.vertical, 10)
            .background(fill)
            .overlay(RoundedRectangle(cornerRadius: 9).stroke(border, lineWidth: 1))
            .cornerRadius(9)
            .opacity(configuration.isPressed ? 0.78 : 1.0)
    }
}

struct GvChipStyle: ButtonStyle {
    var selected: Bool

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: 12, weight: .semibold))
            .foregroundColor(selected ? .white : GvTheme.muted)
            .padding(.horizontal, 12)
            .padding(.vertical, 7)
            .background(selected ? GvTheme.accent : GvTheme.card2)
            .overlay(Capsule().stroke(selected ? GvTheme.accent : GvTheme.line, lineWidth: 1))
            .clipShape(Capsule())
            .opacity(configuration.isPressed ? 0.8 : 1.0)
    }
}

func formatElapsed(_ seconds: Int) -> String {
    let clamped = max(0, seconds)
    let h = clamped / 3600
    let m = (clamped % 3600) / 60
    let s = clamped % 60
    if h > 0 {
        return String(format: "%d:%02d:%02d", h, m, s)
    }
    return String(format: "%02d:%02d", m, s)
}
