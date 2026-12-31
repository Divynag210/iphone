import CryptoKit
import Darwin
import Foundation

enum WireError: Error {
    case closed, badFrame, badPeer
}

/// One TCP connection carrying length-prefixed frames. See docs/PROTOCOL.md.
/// Plain sockets, because they serve the cable in every network state, even airplane mode.
final class Wire {
    /// The cable arrives as a connection from the phone itself.
    let isCable: Bool
    private let socket: Int32
    private let reads = DispatchQueue(label: "ferry.read", qos: .userInitiated)
    private let writes = DispatchQueue(label: "ferry.write", qos: .userInitiated)

    init(_ socket: Int32, isCable: Bool) {
        self.socket = socket
        self.isCable = isCable
        set(SOL_SOCKET, SO_NOSIGPIPE, 1)
        set(IPPROTO_TCP, TCP_NODELAY, 1)
        // A PC that vanished without saying goodbye is noticed within about 20 seconds.
        set(SOL_SOCKET, SO_KEEPALIVE, 1)
        set(IPPROTO_TCP, TCP_KEEPALIVE, 8)
        set(IPPROTO_TCP, TCP_KEEPINTVL, 3)
        set(IPPROTO_TCP, TCP_KEEPCNT, 3)
        set(IPPROTO_TCP, TCP_RXT_CONNDROPTIME, 15)
    }

    deinit { Darwin.close(socket) }

    private func set(_ level: Int32, _ option: Int32, _ value: Int32) {
        var value = value
        setsockopt(socket, level, option, &value, socklen_t(MemoryLayout<Int32>.size))
    }

    /// Ends the connection. Reads and writes in progress fail; the socket closes after they did.
    func cancel() { Darwin.shutdown(socket, SHUT_RDWR) }

    func read(_ count: Int) async throws -> Data {
        try await withCheckedThrowingContinuation { (done: CheckedContinuation<Data, Error>) in
            reads.async {
                var data = Data(count: count)
                var have = 0
                while have < count {
                    let got = data.withUnsafeMutableBytes { Darwin.recv(self.socket, $0.baseAddress! + have, count - have, 0) }
                    if got > 0 {
                        have += got
                    } else if got == 0 || errno != EINTR {
                        return done.resume(throwing: WireError.closed)
                    }
                }
                done.resume(returning: data)
            }
        }
    }

    func write(_ data: Data) async throws {
        try await withCheckedThrowingContinuation { (done: CheckedContinuation<Void, Error>) in
            writes.async {
                var sent = 0
                while sent < data.count {
                    let took = data.withUnsafeBytes { Darwin.send(self.socket, $0.baseAddress! + sent, $0.count - sent, 0) }
                    if took > 0 {
                        sent += took
                    } else if errno != EINTR {
                        return done.resume(throwing: WireError.closed)
                    }
                }
                done.resume()
            }
        }
    }

    func readFrame(max: Int) async throws -> Data {
        let length = try await read(4).bigEndianInteger
        guard length <= max else { throw WireError.badFrame }
        return try await read(length)
    }

    func writeFrame(_ body: Data) async throws {
        try await write(Data(bigEndian: UInt32(body.count)) + body)
    }
}

enum FrameKind: UInt8 {
    case json = 1, data = 2, end = 3
}

/// AES-GCM frames. One sender and one receiver may work at the same time.
final class SecureChannel {
    static let chunk = 256 * 1024
    private static let most = 4 * 1024 * 1024
    private static let tag = 16

    private let wire: Wire
    private let sendKey: SymmetricKey
    private let receiveKey: SymmetricKey
    private var sent: UInt64 = 0
    private var received: UInt64 = 0

    init(_ wire: Wire, sendKey: Data, receiveKey: Data) {
        self.wire = wire
        self.sendKey = SymmetricKey(data: sendKey)
        self.receiveKey = SymmetricKey(data: receiveKey)
    }

    func send(_ kind: FrameKind, _ payload: Data) async throws {
        var plain = Data(capacity: payload.count + 1)
        plain.append(kind.rawValue)
        plain.append(payload)
        let head = Data(bigEndian: UInt32(plain.count + Self.tag))
        let box = try AES.GCM.seal(plain, using: sendKey, nonce: Self.nonce(sent), authenticating: head)
        sent += 1
        var packet = Data(capacity: head.count + plain.count + Self.tag)
        packet.append(head)
        packet.append(box.ciphertext)
        packet.append(box.tag)
        try await wire.write(packet)
    }

    func receive() async throws -> (kind: FrameKind, payload: Data) {
        let head = try await wire.read(4)
        let length = head.bigEndianInteger
        guard length > Self.tag, length <= Self.most else { throw WireError.badFrame }
        let body = try await wire.read(length)
        let box = try AES.GCM.SealedBox(nonce: Self.nonce(received), ciphertext: body.prefix(length - Self.tag), tag: body.suffix(Self.tag))
        received += 1
        let plain = try AES.GCM.open(box, using: receiveKey, authenticating: head)
        guard let first = plain.first, let kind = FrameKind(rawValue: first) else { throw WireError.badFrame }
        return (kind, plain.dropFirst())
    }

    func send(json: [String: Any]) async throws {
        try await send(.json, JSONSerialization.data(withJSONObject: json))
    }

    /// Closes a stream of data frames with the size of the whole file.
    func send(end total: Int64) async throws {
        try await send(.end, Data(bigEndian: total))
    }

    private static func nonce(_ counter: UInt64) throws -> AES.GCM.Nonce {
        try AES.GCM.Nonce(data: Data(count: 4) + Data(bigEndian: counter))
    }
}

extension Data {
    init<T: FixedWidthInteger>(bigEndian value: T) {
        self = Swift.withUnsafeBytes(of: value.bigEndian) { Data($0) }
    }

    var bigEndianInteger: Int {
        reduce(0) { $0 << 8 | Int($1) }
    }
}
