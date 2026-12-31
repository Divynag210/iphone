import Darwin
import dnssd
import Foundation

/// Everything a connection works with. Members may be used from any thread.
final class Services {
    let pairings = PairingStore()
    let photos = PhotoStore()
    let files = FileStore()
    let outbox = Outbox()
    let events = EventHub()
    weak var model: AppModel?
}

/// Listens for the PC. The cable needs only the listener; Wi-Fi also needs the Bonjour
/// announcement. They are separate so the cable keeps working when someone says no to
/// Local Network access.
final class Server {
    static let port: UInt16 = 47811
    private static let policyDenied: DNSServiceErrorType = -65570 // kDNSServiceErr_PolicyDenied

    private let services: Services
    private let queue = DispatchQueue(label: "ferry.server")
    private var listener: DispatchSourceRead?
    private var announcement: DNSServiceRef?
    private var sessions: [ObjectIdentifier: Session] = [:]
    private var isWanted = false

    init(_ services: Services) {
        self.services = services
    }

    func start() {
        queue.async {
            self.isWanted = true
            self.open()
            self.announce()
        }
    }

    /// Everything is closed when this returns.
    func stop() {
        queue.sync {
            isWanted = false
            listener?.cancel()
            listener = nil
            withdraw()
            for session in sessions.values { session.cancel() }
        }
    }

    private func open() {
        guard isWanted, listener == nil else { return }
        let socket = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard socket >= 0 else { return openAgain() }
        var yes: Int32 = 1
        setsockopt(socket, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        var address = sockaddr_in() // All zeros means every interface, the cable's loopback included.
        address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = Self.port.bigEndian
        let bound = withUnsafePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { Darwin.bind(socket, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard bound == 0, Darwin.listen(socket, 16) == 0 else {
            Darwin.close(socket)
            return openAgain()
        }
        _ = fcntl(socket, F_SETFL, O_NONBLOCK)
        let source = DispatchSource.makeReadSource(fileDescriptor: socket, queue: queue)
        source.setEventHandler { [weak self] in self?.welcome(socket) }
        source.setCancelHandler { Darwin.close(socket) }
        source.resume()
        listener = source
    }

    private func openAgain() {
        queue.asyncAfter(deadline: .now() + 1) { [weak self] in self?.open() }
    }

    private func welcome(_ listening: Int32) {
        while true {
            var address = sockaddr_in()
            var length = socklen_t(MemoryLayout<sockaddr_in>.size)
            let socket = withUnsafeMutablePointer(to: &address) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { Darwin.accept(listening, $0, &length) }
            }
            if socket < 0 {
                if [EAGAIN, EINTR, ECONNABORTED].contains(errno) { return }
                // iOS takes sockets away from apps that slept. Open a new one.
                listener?.cancel()
                listener = nil
                return openAgain()
            }
            _ = fcntl(socket, F_SETFL, 0) // Accepted sockets inherit "non-blocking" here.
            let isCable = UInt32(bigEndian: address.sin_addr.s_addr) >> 24 == 127
            serve(Session(Wire(socket, isCable: isCable), services))
        }
    }

    private func serve(_ session: Session) {
        let key = ObjectIdentifier(session)
        sessions[key] = session
        Task.detached(priority: .userInitiated) { [weak self] in
            await session.run()
            self?.queue.async { self?.sessions[key] = nil }
        }
    }

    // Bonjour

    private func announce() {
        guard isWanted, announcement == nil else { return }
        let me = services.pairings.me
        var text = Data()
        for entry in ["id=\(me.id)", "name=\(me.name)"] {
            let bytes = Data(entry.utf8.prefix(255))
            text.append(UInt8(bytes.count))
            text.append(bytes)
        }
        let myself = Unmanaged.passUnretained(self).toOpaque()
        var reference: DNSServiceRef?
        let result = text.withUnsafeBytes { (raw: UnsafeRawBufferPointer) -> DNSServiceErrorType in
            DNSServiceRegister(
                &reference, 0, 0, "Ferry \(me.id.prefix(6))", "_ferrylink._tcp", nil, nil,
                Self.port.bigEndian, UInt16(raw.count), raw.baseAddress,
                { _, _, error, _, _, _, context in
                    guard let context else { return }
                    Unmanaged<Server>.fromOpaque(context).takeUnretainedValue().announced(error)
                },
                myself
            )
        }
        guard result == 0, let reference else { return announced(result) }
        announcement = reference
        DNSServiceSetDispatchQueue(reference, queue)
    }

    private func withdraw() {
        if let announcement { DNSServiceRefDeallocate(announcement) }
        announcement = nil
    }

    private func announced(_ error: DNSServiceErrorType) {
        if error != 0 { withdraw() } // The next start() tries again.
        let isAllowed = error != Self.policyDenied
        let model = services.model
        Task { @MainActor in model?.heardAboutLocalNetwork(isAllowed: isAllowed) }
    }
}

/// Passes news to every connected PC.
final class EventHub {
    enum Event {
        case tick, outbox, photos, files
    }

    private let lock = NSLock()
    private var listeners: [UUID: AsyncStream<Event>.Continuation] = [:]

    func listen() -> (id: UUID, events: AsyncStream<Event>) {
        let id = UUID()
        let made = AsyncStream.makeStream(of: Event.self)
        lock.withLock { listeners[id] = made.continuation }
        return (id, made.stream)
    }

    func post(_ event: Event) {
        let all = lock.withLock { Array(listeners.values) }
        for listener in all { listener.yield(event) }
    }

    func stop(_ id: UUID) {
        let listener = lock.withLock { listeners.removeValue(forKey: id) }
        listener?.finish()
    }
}
