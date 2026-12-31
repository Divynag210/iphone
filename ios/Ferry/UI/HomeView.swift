import Photos
import PhotosUI
import SwiftUI

struct HomeView: View {
    let model: AppModel
    @State private var isPickingPhotos = false
    @State private var isPickingFiles = false
    @State private var showsSettings = false
    @State private var picked: [PhotosPickerItem] = []
    @Environment(\.openURL) private var openURL

    var body: some View {
        VStack(spacing: 0) {
            header
            ScrollView {
                VStack(alignment: .leading, spacing: 24) {
                    sending
                    if let notice = model.notice {
                        Label(notice, systemImage: "exclamationmark.triangle").font(.subheadline).foregroundStyle(Theme.bad)
                    }
                    if model.transfers.isEmpty { guidance } else { transfers }
                    received
                }
                .padding(20)
            }
        }
        .background(Theme.background.ignoresSafeArea())
        .foregroundStyle(Theme.ink)
        .overlay {
            if let request = model.pairing { PairingView(model: model, request: request).transition(.opacity) }
        }
        .animation(.easeOut(duration: 0.25), value: model.pairing?.id)
        .sheet(isPresented: $showsSettings) { SettingsView(model: model) }
        .photosPicker(isPresented: $isPickingPhotos, selection: $picked, matching: .any(of: [.images, .videos]), photoLibrary: .shared())
        .fileImporter(isPresented: $isPickingFiles, allowedContentTypes: [.item], allowsMultipleSelection: true) { result in
            if case .success(let urls) = result { model.send(files: urls) }
        }
        .onChange(of: picked) { _, items in
            guard !items.isEmpty else { return }
            picked = []
            Task { await model.send(photos: items) }
        }
        .onChange(of: model.pairing?.id) { _, id in
            // The code must not hide behind another screen.
            if id != nil { (showsSettings, isPickingPhotos, isPickingFiles) = (false, false, false) }
        }
    }

    // The picture

    private var header: some View {
        VStack(spacing: 2) {
            Text(title).font(.title2.weight(.semibold))
            Text(subtitle).font(.subheadline).monospacedDigit().opacity(0.85)
            Spacer(minLength: 136)
        }
        .multilineTextAlignment(.center)
        .fixedSize(horizontal: false, vertical: true)
        .padding(.top, 10)
        .padding(.horizontal, 52)
        .frame(maxWidth: .infinity)
        .overlay(alignment: .topTrailing) {
            Button { showsSettings = true } label: {
                Image(systemName: "gearshape.fill").font(.title3).frame(width: 48, height: 48)
            }
            .accessibilityLabel("Settings")
        }
        .foregroundStyle(.white)
        .background { CrossingView(kind: kind, isMoving: current != nil, toPhone: current?.toPhone ?? false, progress: current?.progress ?? 0).ignoresSafeArea(edges: .top) }
    }

    private var kind: LinkKind {
        guard let connection = model.connection else { return .none }
        return connection.isCable ? .cable : .wifi
    }

    /// The PC knows its whole queue. Until it says so, the first moving file has to do.
    private var current: (toPhone: Bool, progress: Double)? {
        if let activity = model.activity { return (activity.toPhone, activity.progress) }
        guard let first = model.transfers.first(where: { $0.state == .moving }) else { return nil }
        return (first.toPhone, first.fraction)
    }

    private var title: String {
        guard let connection = model.connection else { return "Ready for your PC" }
        return connection.isCable ? "Connected by cable" : "Connected over Wi-Fi"
    }

    private var subtitle: String {
        guard let connection = model.connection else { return "Open Ferry on it to connect" }
        guard let activity = model.activity else { return connection.pcName }
        let speed = activity.speed > 500_000 ? String(format: ", %.0f MB/s", activity.speed / 1e6) : ""
        return "\(activity.toPhone ? "Receiving" : "Copying") \(activity.item) of \(activity.items)\(speed)"
    }

    // What this phone can do

    private var sending: some View {
        HStack(spacing: 12) {
            Button {
                Task {
                    // With access to the library the originals go over, not converted copies.
                    if PhotoStore.access == .ask { _ = await PHPhotoLibrary.requestAuthorization(for: .readWrite) }
                    isPickingPhotos = true
                }
            } label: { Label("Send photos", systemImage: "photo.on.rectangle") }
                .buttonStyle(WideButton(isMain: true))
            Button { isPickingFiles = true } label: { Label("Send files", systemImage: "doc") }
                .buttonStyle(WideButton())
        }
    }

    @ViewBuilder private var guidance: some View {
        if model.connection == nil {
            VStack(alignment: .leading, spacing: 16) {
                step(1, "Open Ferry on your PC", nil)
                step(2, "Plug in the cable", "Or join the same Wi-Fi with both.")
                if model.pcs.isEmpty { step(3, "Compare the code and tap Allow", "Only the first time.") }
            }
        } else {
            Text("Copy photos and files from the PC, or send something from here.").foregroundStyle(Theme.muted)
        }
    }

    private func step(_ number: Int, _ text: String, _ detail: String?) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 14) {
            Text("\(number)").font(.headline).foregroundStyle(Theme.accent).frame(minWidth: 14)
            VStack(alignment: .leading, spacing: 2) {
                Text(text)
                if let detail { Text(detail).font(.subheadline).foregroundStyle(Theme.muted) }
            }
        }
        .accessibilityElement(children: .combine)
    }

    private var transfers: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack {
                Text("Transfers").font(.headline)
                Spacer()
                if model.transfers.contains(where: { $0.state == .done || $0.state == .interrupted }) {
                    Button("Clear") { model.clearFinished() }.font(.subheadline).tint(Theme.accent)
                }
            }
            .padding(.bottom, 4)
            if model.transfers.contains(where: { $0.state == .moving }) {
                Text("Keep Ferry open until it is done.").font(.subheadline).foregroundStyle(Theme.muted).padding(.bottom, 8)
            }
            LazyVStack(spacing: 0) {
                ForEach(model.transfers) { TransferRow(transfer: $0, isConnected: model.connection != nil, takeBack: model.takeBack) }
            }
        }
    }

    private var received: some View {
        Button {
            let folder = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
            if let url = URL(string: "shareddocuments://" + folder.path) { openURL(url) }
        } label: {
            Label("Files from your PC", systemImage: "folder").font(.body.weight(.medium)).frame(minHeight: 44)
        }
        .tint(Theme.accent)
    }
}

private struct TransferRow: View {
    let transfer: Transfer
    let isConnected: Bool
    let takeBack: (Transfer) -> Void

    var body: some View {
        HStack(spacing: 14) {
            Image(systemName: transfer.state == .done ? "checkmark" : transfer.toPhone ? "arrow.down" : "arrow.up")
                .font(.body.weight(.semibold))
                .foregroundStyle(transfer.state == .done ? Theme.good : Theme.accent)
                .frame(width: 22)
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 4) {
                Text(transfer.name).lineLimit(1).truncationMode(.middle)
                if transfer.state == .moving, transfer.size > 0 { ProgressView(value: transfer.fraction).tint(Theme.accent) }
                Text(detail).font(.footnote).monospacedDigit().foregroundStyle(Theme.muted)
            }
            Spacer(minLength: 0)
            if transfer.state == .waiting {
                Button { takeBack(transfer) } label: { Image(systemName: "xmark").frame(width: 44, height: 44) }
                    .foregroundStyle(Theme.muted)
                    .accessibilityLabel("Do not send \(transfer.name)")
            }
        }
        .padding(.vertical, 10)
        .overlay(alignment: .bottom) { Rectangle().fill(Theme.line).frame(height: 0.5) }
        .accessibilityElement(children: .combine)
    }

    private var detail: String {
        let size = transfer.size >= 0 ? transfer.size.formatted(.byteCount(style: .file)) : ""
        let moved = transfer.moved.formatted(.byteCount(style: .file))
        switch transfer.state {
        case .waiting: return isConnected ? "Waiting" : "Goes when your PC is connected"
        case .moving: return size.isEmpty ? moved : "\(moved) of \(size)"
        case .interrupted: return isConnected ? "Stopped" : "Continues when your PC is back"
        case .done: return [size, transfer.note ?? ""].filter { !$0.isEmpty }.joined(separator: ", ")
        }
    }
}
