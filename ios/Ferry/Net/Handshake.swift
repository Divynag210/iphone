import CryptoKit
import Foundation

/// One end of the link: a stable id and a name to show people.
struct Peer {
    let id: String
    let name: String
}

struct HandshakeMessage: Codable {
    var type: String
    var v: Int?
    var mode: String?
    var id: String?
    var name: String?
    var commit: Data?
    var pub: Data?
    var nonce: Data?
    var mac: Data?
}

/// The phone's half of pairing and reconnecting, as described in docs/PROTOCOL.md.
/// windows/Ferry.Core/Wire/Handshake.cs is the other half.
enum Handshake {
    struct Outcome {
        let channel: SecureChannel
        let pc: Peer
        let pairKey: Data
    }

    /// `allow` shows the code and waits for the person. It also gets the PC's next message, which
    /// fails when the PC gives up, so the question can be taken off the screen.
    static func accept(
        _ wire: Wire,
        me: Peer,
        keyFor: (String) -> Data?,
        allow: (_ code: String, _ pc: Peer, _ next: Task<HandshakeMessage, Error>) async -> Bool
    ) async throws -> Outcome {
        let myKey = P256.KeyAgreement.PrivateKey()
        let myPub = myKey.publicKey.x963Representation
        let myNonce = Data((0..<32).map { _ in UInt8.random(in: UInt8.min...UInt8.max) })

        let hello = try await receive(wire, "hello")
        guard let pcId = hello.id else { throw WireError.badFrame }
        let pc = Peer(id: pcId, name: hello.name ?? "PC")
        let keys: SessionKeys
        let pairKey: Data
        let proof: HandshakeMessage

        if hello.mode == "pair" {
            try await send(wire, HandshakeMessage(type: "hello", id: me.id, name: me.name, pub: myPub, nonce: myNonce))
            let reveal = try await receive(wire, "reveal")
            guard let pub = reveal.pub, let nonce = reveal.nonce, hello.commit == hash("ferry/1 commit", pub, nonce) else { throw WireError.badPeer }
            let transcript = transcriptOf(mode: 0, [Data(pc.id.utf8), Data(me.id.utf8), pub, nonce, myPub, myNonce])
            let secret = try agree(myKey, pub)
            pairKey = derive(secret, salt: transcript, info: Data("ferry/1 pair".utf8), count: 32)
            keys = SessionKeys(secret: secret, pairKey: pairKey, transcript: transcript)

            let next = Task { try await receive(wire, "auth") }
            guard await allow(codeFor(transcript), pc, next) else {
                try await send(wire, HandshakeMessage(type: "deny"))
                throw WireError.badPeer
            }
            try await send(wire, HandshakeMessage(type: "allow", mac: keys.phoneMac))
            proof = try await next.value
        } else {
            guard let known = keyFor(pc.id) else {
                try await send(wire, HandshakeMessage(type: "unpaired", id: me.id))
                throw WireError.badPeer
            }
            guard let pub = hello.pub, let nonce = hello.nonce else { throw WireError.badFrame }
            let transcript = transcriptOf(mode: 1, [Data(pc.id.utf8), Data(me.id.utf8), pub, nonce, myPub, myNonce])
            pairKey = known
            keys = SessionKeys(secret: try agree(myKey, pub), pairKey: pairKey, transcript: transcript)
            try await send(wire, HandshakeMessage(type: "hello", id: me.id, name: me.name, pub: myPub, nonce: myNonce, mac: keys.phoneMac))
            proof = try await receive(wire, "auth")
        }

        guard let mac = proof.mac, keys.isFromPC(mac) else { throw WireError.badPeer }
        let channel = SecureChannel(wire, sendKey: keys.phoneToPC, receiveKey: keys.pcToPhone)
        return Outcome(channel: channel, pc: pc, pairKey: pairKey)
    }

    private struct SessionKeys {
        let pcToPhone: Data
        let phoneToPC: Data
        private let confirm: SymmetricKey

        init(secret: Data, pairKey: Data, transcript: Data) {
            let bytes = Handshake.derive(secret, salt: pairKey, info: Data("ferry/1 session".utf8) + transcript, count: 96)
            pcToPhone = Data(bytes[0..<32])
            phoneToPC = Data(bytes[32..<64])
            confirm = SymmetricKey(data: Data(bytes[64..<96]))
        }

        var phoneMac: Data {
            Data(HMAC<SHA256>.authenticationCode(for: Data("phone".utf8), using: confirm))
        }

        func isFromPC(_ mac: Data) -> Bool {
            HMAC<SHA256>.isValidAuthenticationCode(mac, authenticating: Data("pc".utf8), using: confirm)
        }
    }

    private static func transcriptOf(mode: UInt8, _ parts: [Data]) -> Data {
        var hasher = SHA256()
        hasher.update(data: Data("ferry/1".utf8))
        hasher.update(data: Data([mode]))
        for part in parts {
            hasher.update(data: Data(bigEndian: UInt16(part.count)))
            hasher.update(data: part)
        }
        return Data(hasher.finalize())
    }

    private static func codeFor(_ transcript: Data) -> String {
        let number = hash("ferry/1 code", transcript).prefix(4).bigEndianInteger % 1_000_000
        return String(format: "%06d", number)
    }

    private static func hash(_ label: String, _ parts: Data...) -> Data {
        var hasher = SHA256()
        hasher.update(data: Data(label.utf8))
        for part in parts { hasher.update(data: part) }
        return Data(hasher.finalize())
    }

    private static func agree(_ mine: P256.KeyAgreement.PrivateKey, _ other: Data) throws -> Data {
        let key = try P256.KeyAgreement.PublicKey(x963Representation: other)
        return try mine.sharedSecretFromKeyAgreement(with: key).withUnsafeBytes { Data($0) }
    }

    private static func derive(_ secret: Data, salt: Data, info: Data, count: Int) -> Data {
        HKDF<SHA256>.deriveKey(inputKeyMaterial: SymmetricKey(data: secret), salt: salt, info: info, outputByteCount: count)
            .withUnsafeBytes { Data($0) }
    }

    private static func send(_ wire: Wire, _ message: HandshakeMessage) async throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = .withoutEscapingSlashes
        try await wire.writeFrame(encoder.encode(message))
    }

    private static func receive(_ wire: Wire, _ expected: String) async throws -> HandshakeMessage {
        let body = try await wire.readFrame(max: 16 * 1024)
        let message = try JSONDecoder().decode(HandshakeMessage.self, from: body)
        guard message.type == expected else { throw WireError.badFrame }
        return message
    }
}
