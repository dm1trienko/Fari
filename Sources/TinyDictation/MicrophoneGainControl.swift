import SwiftUI

struct MicrophoneGainControl: View {
    let gain: Double
    let onChange: (Double) -> Void

    private var percent: Int {
        guard gain.isFinite else { return 100 }
        return Int((max(0.25, min(2, gain)) * 100).rounded())
    }

    private var selection: Binding<Double> {
        Binding(get: { Double(percent) }, set: { onChange($0 / 100) })
    }

    var body: some View {
        VStack(spacing: 5) {
            HStack(spacing: 7) {
                Text("Усиление")
                    .font(.system(size: 13))
                    .accessibilityHidden(true)
                Spacer()
                resetButton
                    .controlSize(.small)
                    .disabled(percent == 100)
                    .help("Вернуть усиление 100%")
                    .accessibilityLabel("Вернуть усиление 100 процентов")
                Text("\(percent)%")
                    .font(.system(size: 13, weight: .medium).monospacedDigit())
                    .frame(minWidth: 40, alignment: .trailing)
                    .accessibilityHidden(true)
            }
            slider
                .labelsHidden()
                .transaction { $0.animation = nil }
                .accessibilityLabel("Усиление микрофона")
                .accessibilityValue("\(percent) процентов")
        }
    }

    @ViewBuilder private var slider: some View {
        if #available(macOS 26, *) {
            Slider(value: selection, in: 25...200, step: 5, neutralValue: 100) {
                Text("Усиление микрофона")
            }
            .sliderThumbVisibility(.visible)
        } else {
            Slider(value: selection, in: 25...200, step: 5) { Text("Усиление микрофона") }
        }
    }

    private var resetButton: some View {
        Button { onChange(1) } label: {
            Image(systemName: "arrow.counterclockwise")
        }
        .dictationButton()
    }
}
