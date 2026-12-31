import SwiftUI

/// Asks whether a new PC may connect. It covers the whole screen until there is an answer.
struct PairingView: View {
    let model: AppModel
    let request: PairingRequest

    var body: some View {
        ZStack(alignment: .bottom) {
            Color.black.opacity(0.55).ignoresSafeArea()
            VStack(spacing: 20) {
                Text("Allow \(request.pc.name)?").font(.title2.weight(.semibold))
                Text(request.isCable ? "It is connected by cable. Your PC should show this code:" : "It is on the same Wi-Fi. Your PC should show this code:")
                    .foregroundStyle(Theme.muted)
                code
                Text("It can then see your photos and the Ferry folder while Ferry is open.")
                    .font(.subheadline).foregroundStyle(Theme.muted)
                VStack(spacing: 10) {
                    Button("Allow") { model.answer(request, allow: true) }.buttonStyle(WideButton(isMain: true))
                    Button("Don't Allow") { model.answer(request, allow: false) }.buttonStyle(WideButton())
                }
            }
            .multilineTextAlignment(.center)
            .fixedSize(horizontal: false, vertical: true)
            .padding(24)
            .frame(maxWidth: .infinity)
            .background(Theme.surface, in: RoundedRectangle(cornerRadius: 28))
            .padding(8)
        }
        .foregroundStyle(Theme.ink)
        .accessibilityAddTraits(.isModal)
        .sensoryFeedback(.warning, trigger: request.id)
    }

    private var code: some View {
        HStack(spacing: 6) {
            ForEach(Array(request.code.enumerated()), id: \.offset) { index, digit in
                Text(String(digit))
                    .font(.system(size: 32, weight: .semibold, design: .rounded))
                    .monospacedDigit()
                    .frame(width: 44, height: 58)
                    .background(Theme.accentSoft, in: RoundedRectangle(cornerRadius: 10))
                    .padding(.trailing, index == 2 ? 10 : 0)
            }
        }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(request.code.map(String.init).joined(separator: " "))
    }
}
