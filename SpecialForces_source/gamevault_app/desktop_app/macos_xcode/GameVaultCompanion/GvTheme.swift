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
    static let red = Color(red: 248/255, green: 113/255, blue: 113/255)
}

struct GvCard<Content: View>: View {
    let content: Content
    init(@ViewBuilder content: () -> Content) { self.content = content() }

    var body: some View {
        content
            .padding(14)
            .background(GvTheme.card)
            .overlay(RoundedRectangle(cornerRadius: 8).stroke(GvTheme.line, lineWidth: 1))
            .cornerRadius(8)
    }
}

struct GvKpiCard: View {
    let title: String
    let value: String
    var highlight: Bool = false

    var body: some View {
        GvCard {
            VStack(alignment: .leading, spacing: 6) {
                Text(value)
                    .font(.system(size: 20, weight: .bold))
                    .foregroundColor(highlight ? GvTheme.accent : .white)
                    .lineLimit(1)
                Text(title)
                    .font(.system(size: 11))
                    .foregroundColor(GvTheme.muted)
                    .lineLimit(1)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }
}

struct GvButtonStyle: ButtonStyle {
    var primary: Bool = false

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: 12, weight: .bold))
            .foregroundColor(.white)
            .padding(.horizontal, 12)
            .padding(.vertical, 6)
            .background(primary ? GvTheme.accent : GvTheme.card2)
            .overlay(RoundedRectangle(cornerRadius: 6).stroke(primary ? GvTheme.accent : GvTheme.line, lineWidth: 1))
            .cornerRadius(6)
            .opacity(configuration.isPressed ? 0.8 : 1.0)
    }
}
