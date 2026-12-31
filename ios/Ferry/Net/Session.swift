import Foundation

/// An answer of "no" that is fit to show on the PC.
struct Refusal: Error {
    let code: String
    let message: String

    static let gone = Refusal(code: "notfound", message: "That item is no longer on the iPhone.")
}

/// A request from the PC. Which fields are set depends on `op`.
struct Ask: Decodable {
    let op: String
    var id: String?
    var px: Int?
    var offset: Int64?
    var limit: Int?
    var path: String?
    var from: String?
    var part: String?
    var jpeg: Bool?
    var upload: String?
    var name: String?
    var size: Int64?
    var modified: Double?
    var photos: Bool?
    var activity: Activity?
}

/// What the PC is copying right now, over its whole queue.
struct Activity: Decodable {
    let toPhone: Bool
    let progress: Double
    let item: Int
    let items: Int
    let speed: Double
}

/// Shows news on the screen, in order. The network never waits for that: when it did, a busy
/// screen held back the signs of life, and the PC gave up on a healthy connection.
private func onScreen(_ show: @escaping @MainActor () -> Void) {
    DispatchQueue.main.async { MainActor.assumeIsolated(show) }
}

/// Serves one connection from the PC.
final class Session {
    private let wire: Wire
    private let services: Services
    private var opened: (source: ReadSource, id: String)?

    init(_ wire: Wire, _ services: Services) {
        self.wire = wire
        self.services = services
    }

    func cancel() { wire.cancel() }

    func run() async {
        // Whoever connects has ten seconds to say hello.
        let patience = DispatchWorkItem { [weak wire] in wire?.cancel() }
        DispatchQueue.global().asyncAfter(deadline: .now() + 10, execute: patience)
        do {
            let isCable = wire.isCable
            let model = services.model
            let link = try await Handshake.accept(
                wire, me: services.pairings.me, keyFor: services.pairings.key,
                allow: { code, pc, next in
                    patience.cancel()
                    return await model?.askToPair(pc, code: code, isCable: isCable, next: next) ?? false
                }
            )
            patience.cancel()
            services.pairings.save(link.pc, key: link.pairKey)
            onScreen { model?.pairingsChanged() }
            try await serve(link.channel, link.pc)
        } catch {
            // The PC hung up or could not prove who it is. Either way this connection is over.
        }
        wire.cancel()
    }

    private func serve(_ channel: SecureChannel, _ pc: Peer) async throws {
        while true {
            let ask = try await receive(channel)
            do {
                switch ask.op {
                case "info":
                    try await channel.send(json: Device.info())
                case "photos":
                    try await channel.send(json: await services.photos.page(offset: Int(ask.offset ?? 0), limit: ask.limit ?? 500))
                case "thumb":
                    try await channel.send(.data, await services.photos.thumbnail(ask.id ?? "", px: ask.px ?? 240))
                case "files":
                    try await channel.send(json: ["items": services.files.list(ask.path ?? "")])
                case "open":
                    try await channel.send(json: await open(ask))
                case "read":
                    try await read(channel, from: ask.offset ?? 0)
                case "write":
                    try await write(channel, ask)
                case "done":
                    let id = ask.id ?? ""
                    services.outbox.remove(id)
                    onScreen { [services] in services.model?.finished(id, note: "On the PC") }
                    try await channel.send(json: ["ok": true])
                case "events":
                    return try await sendEvents(channel, pc)
                default:
                    throw Refusal(code: "unknown", message: "This iPhone app is older than the PC app. Update it.")
                }
            } catch let refusal as Refusal {
                try await channel.send(json: ["ok": false, "code": refusal.code, "error": refusal.message])
            }
        }
    }

    private func receive(_ channel: SecureChannel) async throws -> Ask {
        let frame = try await channel.receive()
        guard frame.kind == .json else { throw WireError.badFrame }
        return try JSONDecoder().decode(Ask.self, from: frame.payload)
    }

    // To the PC

    private func open(_ ask: Ask) async throws -> [String: Any] {
        let source: ReadSource
        let id: String
        switch ask.from {
        case "photo":
            source = try await services.photos.open(ask.id ?? "", motion: ask.part == "motion", jpeg: ask.jpeg ?? false)
            id = "photo \(ask.id ?? "") \(ask.part ?? "")"
        case "file":
            source = try FileSource(services.files.resolve(ask.path ?? ""))
            id = "file \(ask.path ?? "")"
        default:
            guard let item = services.outbox.find(ask.id ?? "") else { throw Refusal.gone }
            source = try await item.open()
            id = item.id
        }
        opened = (source, id)
        return ["name": source.name, "size": source.size, "created": source.created, "modified": source.modified]
    }

    private func read(_ channel: SecureChannel, from offset: Int64) async throws {
        guard let (source, id) = opened else { throw Refusal.gone }
        let meter = Meter(services.model, Transfer(id: id, name: source.name, toPhone: false, size: source.size, moved: offset, state: .moving))
        do {
            let total = try await source.stream(from: offset) { chunk in
                try await channel.send(.data, chunk)
                meter.add(chunk.count)
            }
            try await channel.send(end: total)
            // Things sent from this phone are finished when the PC says "done".
            if services.outbox.find(id) == nil { meter.finish("On the PC") }
        } catch {
            meter.stop()
            throw error
        }
    }

    // From the PC

    private func write(_ channel: SecureChannel, _ ask: Ask) async throws {
        guard let upload = ask.upload, let name = ask.name, let size = ask.size else { throw WireError.badFrame }
        let part = try services.files.beginUpload(upload, size: size)
        defer { part.close() }
        try await channel.send(json: ["offset": part.length])
        let meter = Meter(services.model, Transfer(id: upload, name: name, toPhone: true, size: size, moved: part.length, state: .moving))
        do {
            receiving: while true {
                let frame = try await channel.receive()
                switch frame.kind {
                case .data:
                    try part.append(frame.payload)
                    meter.add(frame.payload.count)
                case .end:
                    guard frame.payload.bigEndianInteger == Int(part.length) else { throw WireError.badFrame }
                    break receiving
                case .json:
                    throw WireError.badFrame
                }
            }
            part.close()
            let modified = Date(timeIntervalSince1970: ask.modified ?? Date().timeIntervalSince1970)
            if ask.photos == true, await services.photos.save(part.url, name: name) {
                try await channel.send(json: ["savedTo": "photos", "name": name])
                meter.finish("Saved to Photos")
            } else {
                let saved = try services.files.keep(part.url, name: name, folder: ask.path ?? "", modified: modified)
                try await channel.send(json: ["savedTo": "files", "name": saved])
                meter.finish("Saved to Files")
                services.events.post(.files)
            }
        } catch {
            meter.stop()
            throw error
        }
    }

    // News for the PC

    private func sendEvents(_ channel: SecureChannel, _ pc: Peer) async throws {
        let (id, events) = services.events.listen()
        let services = self.services
        let heard = LastHeard()
        let ears = Task {
            defer { services.events.stop(id) }
            while true {
                let ask = try await self.receive(channel)
                heard.now()
                onScreen { services.model?.hear(ask.activity) }
            }
        }
        let clock = Task {
            while !Task.isCancelled {
                services.events.post(.tick)
                try await Task.sleep(for: .seconds(2))
            }
        }
        let isCable = wire.isCable
        onScreen { services.model?.connected(id, pcName: pc.name, isCable: isCable) }
        defer {
            ears.cancel()
            clock.cancel()
            services.events.stop(id)
            wire.cancel()
            onScreen { services.model?.disconnected(id) }
        }

        try await sendOutbox(channel)
        for await event in events {
            switch event {
            case .tick:
                guard heard.secondsAgo < 8 else { throw WireError.closed }
                let battery = Device.battery
                try await channel.send(json: ["event": "ping", "battery": battery.level, "charging": battery.charging])
            case .outbox: try await sendOutbox(channel)
            case .photos: try await channel.send(json: ["event": "photos"])
            case .files: try await channel.send(json: ["event": "files"])
            }
        }
    }

    private func sendOutbox(_ channel: SecureChannel) async throws {
        let items: [[String: Any]] = services.outbox.all.map { ["id": $0.id, "name": $0.name, "size": $0.size] }
        try await channel.send(json: ["event": "outbox", "items": items])
    }
}

/// Tells the screen about progress, a few times a second at most.
private final class Meter {
    private let model: AppModel?
    private let id: String
    private var moved: Int64
    private var told = Date.distantPast

    init(_ model: AppModel?, _ transfer: Transfer) {
        self.model = model
        id = transfer.id
        moved = transfer.moved
        onScreen { model?.began(transfer) }
    }

    func add(_ bytes: Int) {
        moved += Int64(bytes)
        guard Date().timeIntervalSince(told) > 0.15 else { return }
        told = Date()
        onScreen { [model, id, moved] in model?.moved(id, to: moved) }
    }

    func finish(_ note: String) {
        onScreen { [model, id, moved] in
            model?.moved(id, to: moved)
            model?.finished(id, note: note)
        }
    }

    func stop() { onScreen { [model, id] in model?.interrupted(id) } }
}

private final class LastHeard {
    private let lock = NSLock()
    private var time = Date()

    func now() { lock.withLock { time = Date() } }
    var secondsAgo: TimeInterval { lock.withLock { Date().timeIntervalSince(time) } }
}
