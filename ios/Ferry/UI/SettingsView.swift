import Photos
import SwiftUI

struct SettingsView: View {
    let model: AppModel
    @State private var photos = PhotoStore.access
    @State private var addresses = Device.addresses
    @Environment(\.dismiss) private var dismiss
    @Environment(\.openURL) private var openURL
    @Environment(\.scenePhase) private var phase

    var body: some View {
        NavigationStack {
            List {
                Section {
                    permission("Photos", photosDetail, isOn: photos == .full) {
                        if photos == .ask {
                            Task {
                                _ = await PHPhotoLibrary.requestAuthorization(for: .readWrite)
                                photos = PhotoStore.access
                            }
                        } else {
                            openSettings()
                        }
                    }
                    permission("Local Network", networkDetail, isOn: model.localNetwork == .on, action: openSettings)
                } header: {
                    Text("Permissions")
                } footer: {
                    Text("The cable needs no permission here. When iOS asks whether to trust the computer, tap Trust.")
                }

                Section("Paired PCs") {
                    if model.pcs.isEmpty { Text("None yet").foregroundStyle(Theme.muted) }
                    ForEach(model.pcs) { pc in
                        HStack {
                            Text(pc.name)
                            Spacer()
                            Button("Forget", role: .destructive) { model.forget(pc) }.foregroundStyle(Theme.bad)
                        }
                    }
                }

                Section {
                    LabeledContent("Address", value: addresses.first ?? "Not on Wi-Fi").textSelection(.enabled)
                } header: {
                    Text("Wi-Fi")
                } footer: {
                    Text("If the PC does not find this iPhone, type this address in Ferry's settings on the PC.")
                }
            }
            .navigationTitle("Settings")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar { ToolbarItem(placement: .confirmationAction) { Button("Done") { dismiss() } } }
        }
        .tint(Theme.accent)
        .onChange(of: phase) { _, _ in
            photos = PhotoStore.access
            addresses = Device.addresses
        }
    }

    private var photosDetail: String {
        switch photos {
        case .full: return "Your PC can show and copy everything"
        case .limited: return "Only the photos you chose"
        case .denied: return "Off. Your PC cannot see your photos"
        case .ask: return "Needed to show your photos on the PC"
        }
    }

    private var networkDetail: String {
        switch model.localNetwork {
        case .on: return "Your PC finds this iPhone on Wi-Fi"
        case .off: return "Off. Only the cable works"
        case .unknown: return "Needed for Wi-Fi, not for the cable"
        }
    }

    private func permission(_ name: String, _ detail: String, isOn: Bool, action: @escaping () -> Void) -> some View {
        HStack {
            VStack(alignment: .leading, spacing: 2) {
                Text(name)
                Text(detail).font(.subheadline).foregroundStyle(Theme.muted)
            }
            Spacer()
            if isOn {
                Image(systemName: "checkmark").foregroundStyle(Theme.good).accessibilityLabel("On")
            } else {
                Button("Change", action: action)
            }
        }
    }

    private func openSettings() {
        if let url = URL(string: UIApplication.openSettingsURLString) { openURL(url) }
    }
}
