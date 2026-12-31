import Observation
import Photos
import PhotosUI
import SwiftUI

/// One file on its way, or one that has arrived.
struct Transfer: Identifiable {
    enum State { case waiting, moving, interrupted, done }

    let id: String
    var name: String
    var toPhone: Bool
    var size: Int64
    var moved: Int64
    var state: State
    var note: String?

    var fraction: Double { size > 0 ? min(1, Double(moved) / Double(size)) : 0 }
}

/// A PC that wants to pair, waiting for an answer.
struct PairingRequest: Identifiable {
    let id = UUID()
    let pc: Peer
    let code: String
    let isCable: Bool
}

/// What the screens show. Connections report here from their own threads.
@MainActor @Observable
final class AppModel {
    enum Permission { case unknown, on, off }

    struct Connection {
        let pcName: String
        let isCable: Bool
    }

    private(set) var connections: [UUID: Connection] = [:]
    private(set) var transfers: [Transfer] = []
    private(set) var activity: Activity?
    private(set) var pairing: PairingRequest?
    private(set) var localNetwork = Permission.unknown
    private(set) var pcs: [PairingStore.PC] = []
    var notice: String?

    @ObservationIgnored private let services: Services
    @ObservationIgnored private let server: Server
    @ObservationIgnored private var decision: CheckedContinuation<Bool, Never>?
    @ObservationIgnored private var background = UIBackgroundTaskIdentifier.invalid

    init() {
        let services = Services()
        self.services = services
        server = Server(services)
        services.model = self
        services.photos.onChange = { services.events.post(.photos) }
        pcs = services.pairings.all
        Device.readBattery()
        #if targetEnvironment(simulator)
        prepareDemo()
        #endif
    }

    // The app comes and goes

    func entered(_ phase: ScenePhase) {
        if phase == .active {
            endBackground()
            server.start()
        } else if phase == .background, background == .invalid {
            // iOS grants about half a minute more, enough to finish small things.
            background = UIApplication.shared.beginBackgroundTask { [weak self] in
                MainActor.assumeIsolated {
                    self?.server.stop()
                    self?.endBackground()
                }
            }
        }
    }

    private func endBackground() {
        guard background != .invalid else { return }
        UIApplication.shared.endBackgroundTask(background)
        background = .invalid
    }

    // Connection

    /// The cable wins when there are several.
    var connection: Connection? { connections.values.first { $0.isCable } ?? connections.values.first }

    func connected(_ id: UUID, pcName: String, isCable: Bool) {
        connections[id] = Connection(pcName: pcName, isCable: isCable)
        UIApplication.shared.isIdleTimerDisabled = true // Locking the phone would end the connection.
        #if targetEnvironment(simulator)
        if let seconds = Self.demo("FERRY_STALL").flatMap(Double.init) { Thread.sleep(forTimeInterval: seconds) }
        #endif
    }

    func disconnected(_ id: UUID) {
        connections[id] = nil
        guard connections.isEmpty else { return }
        activity = nil
        UIApplication.shared.isIdleTimerDisabled = false
    }

    func hear(_ activity: Activity?) { self.activity = activity }

    func heardAboutLocalNetwork(isAllowed: Bool) { localNetwork = isAllowed ? .on : .off }

    // Pairing

    /// Shows the code and waits for the answer. The question disappears when the PC gives up.
    func askToPair(_ pc: Peer, code: String, isCable: Bool, next: Task<HandshakeMessage, Error>) async -> Bool {
        if let open = pairing {
            guard open.pc.id == pc.id else { return false } // One question at a time.
            answer(open, allow: false)
        }
        let request = PairingRequest(pc: pc, code: code, isCable: isCable)
        Task {
            if case .failure = await next.result { answer(request, allow: false) }
        }
        #if targetEnvironment(simulator)
        if let seconds = Self.demo("FERRY_AUTO_ALLOW").flatMap(Double.init) {
            Task {
                try? await Task.sleep(for: .seconds(seconds))
                answer(request, allow: true)
            }
        }
        #endif
        return await withCheckedContinuation { done in
            decision = done
            pairing = request
        }
    }

    func answer(_ request: PairingRequest, allow: Bool) {
        guard pairing?.id == request.id else { return }
        pairing = nil
        decision?.resume(returning: allow)
        decision = nil
    }

    func pairingsChanged() { pcs = services.pairings.all }

    func forget(_ pc: PairingStore.PC) {
        services.pairings.forget(pc.id)
        pairingsChanged()
        server.stop() // Its open connections end too.
        server.start()
    }

    // Transfers

    func began(_ transfer: Transfer) {
        if let at = transfers.firstIndex(where: { $0.id == transfer.id }) {
            if transfers[at].state != .done {
                transfers[at] = transfer
                return
            }
            transfers.remove(at: at)
        }
        transfers.insert(transfer, at: 0)
        if transfers.count > 300, let old = transfers.lastIndex(where: { $0.state == .done }) { transfers.remove(at: old) }
    }

    func moved(_ id: String, to moved: Int64) {
        change(id) { $0.moved = moved }
    }

    func finished(_ id: String, note: String) {
        change(id) {
            if $0.size < 0 { $0.size = $0.moved }
            $0.moved = $0.size
            $0.state = .done
            $0.note = note
        }
    }

    func interrupted(_ id: String) {
        let isStillOurs = services.outbox.find(id) != nil
        change(id) { $0.state = isStillOurs ? .waiting : .interrupted }
    }

    private func change(_ id: String, _ update: (inout Transfer) -> Void) {
        guard let at = transfers.firstIndex(where: { $0.id == id }), transfers[at].state != .done else { return }
        update(&transfers[at])
    }

    func clearFinished() {
        transfers.removeAll { $0.state == .done || $0.state == .interrupted }
    }

    // Sending to the PC

    func send(files urls: [URL]) {
        add(urls.compactMap { Outbox.item(for: $0) }, asked: urls.count)
    }

    func send(photos picked: [PhotosPickerItem]) async {
        var items: [Outbox.Item] = []
        for one in picked {
            if let id = one.itemIdentifier, let item = await services.photos.outboxItem(id) {
                items.append(item) // The original, straight from the library.
            } else if let copy = try? await one.loadTransferable(type: PickedCopy.self), let item = Outbox.item(for: copy.url, isCopy: true) {
                items.append(item)
            }
        }
        add(items, asked: picked.count)
    }

    private func add(_ items: [Outbox.Item], asked: Int) {
        services.outbox.add(items)
        for item in items {
            transfers.insert(Transfer(id: item.id, name: item.name, toPhone: false, size: item.size, moved: 0, state: .waiting), at: 0)
        }
        services.events.post(.outbox)
        let missing = asked - items.count
        notice = missing == 0 ? nil : missing == 1 ? "One item could not be read." : "\(missing) items could not be read."
    }

    /// Takes back something the PC has not fetched yet.
    func takeBack(_ transfer: Transfer) {
        services.outbox.remove(transfer.id)
        transfers.removeAll { $0.id == transfer.id }
        services.events.post(.outbox)
    }

    // Trying the app in the simulator, see .github/workflows/build.yml

    #if targetEnvironment(simulator)
    private static func demo(_ name: String) -> String? { ProcessInfo.processInfo.environment[name] }

    private func prepareDemo() {
        guard Self.demo("FERRY_DEMO_OUTBOX") != nil else { return }
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("Hello from the iPhone.txt")
        try? Data(String(repeating: "Sent with Ferry.\n", count: 60_000).utf8).write(to: url)
        send(files: [url])
    }
    #endif
}

/// A picture the picker hands over as a copy, used when Ferry may not read the photo library.
struct PickedCopy: Transferable {
    let url: URL

    static var transferRepresentation: some TransferRepresentation {
        FileRepresentation(importedContentType: .movie) { try PickedCopy(of: $0.file) }
        FileRepresentation(importedContentType: .image) { try PickedCopy(of: $0.file) }
    }

    private init(of file: URL) throws {
        let folder = Outbox.copies.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        url = folder.appendingPathComponent(file.lastPathComponent)
        try FileManager.default.copyItem(at: file, to: url)
    }
}
