import SwiftUI
import UIKit

struct ContentView: View {
    @State private var count = 0

    var body: some View {
        NavigationStack {
            VStack(spacing: 24) {
                Spacer()

                ZStack {
                    RoundedRectangle(cornerRadius: 24, style: .continuous)
                        .fill(Color.accentColor.opacity(0.12))
                        .frame(width: 88, height: 88)
                    Image(systemName: "checkmark.seal.fill")
                        .font(.system(size: 40))
                        .foregroundStyle(Color.accentColor)
                }

                VStack(spacing: 6) {
                    Text("IPA Studio Demo")
                        .font(.title2.bold())
                    Text("Подписано и установлено через IPA Studio")
                        .font(.subheadline)
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                }

                VStack(spacing: 12) {
                    Text("\(count)")
                        .font(.system(size: 56, weight: .semibold, design: .rounded))
                        .contentTransition(.numericText())

                    HStack(spacing: 12) {
                        Button("Сброс") {
                            withAnimation(.spring(response: 0.28, dampingFraction: 0.72)) {
                                count = 0
                            }
                        }
                        .buttonStyle(.bordered)

                        Button("+1") {
                            let generator = UIImpactFeedbackGenerator(style: .light)
                            generator.impactOccurred()
                            withAnimation(.spring(response: 0.28, dampingFraction: 0.72)) {
                                count += 1
                            }
                        }
                        .buttonStyle(.borderedProminent)
                    }
                }
                .padding(22)
                .frame(maxWidth: .infinity)
                .background(Color(.secondarySystemGroupedBackground))
                .clipShape(RoundedRectangle(cornerRadius: 20, style: .continuous))

                Spacer()

                VStack(spacing: 4) {
                    Text("\(UIDevice.current.model) · iOS \(UIDevice.current.systemVersion)")
                        .font(.footnote.monospacedDigit())
                        .foregroundStyle(.secondary)
                    Text(Bundle.main.bundleIdentifier ?? "com.ipastudio.demo")
                        .font(.caption2)
                        .foregroundStyle(.tertiary)
                }
            }
            .padding(24)
            .background(Color(.systemGroupedBackground))
            .navigationBarTitleDisplayMode(.inline)
        }
    }
}
