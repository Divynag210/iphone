import Foundation
import Security
import UIKit

/// The PCs this phone trusts. Their keys live in the Keychain.
final class PairingStore {
    struct PC: Codable, Identifiable {
        let id: String
        var name: String
        var key: Data
    }

    let me: Peer
    private let lock = NSLock()
    private var pcs: [PC] = []

    private static let item: [CFString: Any] = [
        kSecClass: kSecClassGenericPassword,
        kSecAttrService: "app.ferrylink.pairings",
        kSecAttrAccount: "pairings",
    ]

    init() {
        let defaults = UserDefaults.standard
        if let id = defaults.string(forKey: "phoneId") {
            me = Peer(id: id, name: Device.name)
            pcs = Self.load()
        } else {
            // A fresh install starts without friends, even if the Keychain remembers some.
            let id = UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
            defaults.set(id, forKey: "phoneId")
            me = Peer(id: id, name: Device.name)
            SecItemDelete(Self.item as CFDictionary)
        }
    }

    var all: [PC] { lock.withLock { pcs } }

    func key(for pcId: String) -> Data? {
        lock.withLock { pcs.first { $0.id == pcId }?.key }
    }

    func save(_ pc: Peer, key: Data) {
        lock.withLock {
            if pcs.contains(where: { $0.id == pc.id && $0.key == key && $0.name == pc.name }) { return }
            pcs.removeAll { $0.id == pc.id }
            pcs.insert(PC(id: pc.id, name: pc.name, key: key), at: 0)
            store()
        }
    }

    func forget(_ pcId: String) {
        lock.withLock {
            pcs.removeAll { $0.id == pcId }
            store()
        }
    }

    private func store() {
        guard let data = try? JSONEncoder().encode(pcs) else { return }
        let status = SecItemUpdate(Self.item as CFDictionary, [kSecValueData: data] as CFDictionary)
        guard status == errSecItemNotFound else { return }
        var fresh = Self.item
        fresh[kSecValueData] = data
        fresh[kSecAttrAccessible] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        SecItemAdd(fresh as CFDictionary, nil)
    }

    private static func load() -> [PC] {
        var query = item
        query[kSecReturnData] = true
        var found: CFTypeRef?
        guard SecItemCopyMatching(query as CFDictionary, &found) == errSecSuccess, let data = found as? Data else { return [] }
        return (try? JSONDecoder().decode([PC].self, from: data)) ?? []
    }
}

/// Facts about this phone. None of them waits for the screen, so the PC gets its answer even
/// while the app is busy drawing.
enum Device {
    /// iOS only tells apps "iPhone", so the model is more helpful.
    static let name: String = models[identifier] ?? "iPhone"

    private static let identifier: String = {
        if let simulated = ProcessInfo.processInfo.environment["SIMULATOR_MODEL_IDENTIFIER"] { return simulated }
        var system = utsname()
        uname(&system)
        return withUnsafeBytes(of: &system.machine) { String(decoding: $0.prefix { $0 != 0 }, as: UTF8.self) }
    }()

    static func info() -> [String: Any] {
        let power = battery
        let version = ProcessInfo.processInfo.operatingSystemVersion
        let patch = version.patchVersion > 0 ? ".\(version.patchVersion)" : ""
        let home = URL(fileURLWithPath: NSHomeDirectory())
        let space = try? home.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey, .volumeTotalCapacityKey])
        return [
            "name": name,
            "model": name,
            "system": "iOS \(version.majorVersion).\(version.minorVersion)\(patch)",
            "battery": power.level,
            "charging": power.charging,
            "freeBytes": space?.volumeAvailableCapacityForImportantUsage ?? 0,
            "totalBytes": space?.volumeTotalCapacity ?? 0,
            "photoAccess": PhotoStore.access.rawValue,
            "addresses": addresses,
            "appVersion": Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "",
        ]
    }

    private static let lock = NSLock()
    private static var lastBattery = (level: -1.0, charging: false)

    /// As it was a moment ago, because iOS reads the battery only on the main thread.
    static var battery: (level: Double, charging: Bool) {
        DispatchQueue.main.async { MainActor.assumeIsolated { readBattery() } }
        return lock.withLock { lastBattery }
    }

    @MainActor
    static func readBattery() {
        UIDevice.current.isBatteryMonitoringEnabled = true
        let state = UIDevice.current.batteryState
        let now = (level: Double(UIDevice.current.batteryLevel), charging: state == .charging || state == .full)
        lock.withLock { lastBattery = now }
    }

    /// IPv4 addresses on Wi-Fi, and on the personal hotspot when that is on.
    static var addresses: [String] {
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0 else { return [] }
        defer { freeifaddrs(list) }
        var found: [String] = []
        var next = list
        while let entry = next?.pointee {
            next = entry.ifa_next
            guard let address = entry.ifa_addr, address.pointee.sa_family == UInt8(AF_INET) else { continue }
            let interface = String(cString: entry.ifa_name)
            guard interface.hasPrefix("en") || interface.hasPrefix("bridge") else { continue }
            var text = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            if getnameinfo(address, socklen_t(address.pointee.sa_len), &text, socklen_t(text.count), nil, 0, NI_NUMERICHOST) == 0 {
                found.append(String(cString: text))
            }
        }
        return found
    }

    private static let models = [
        "iPhone11,2": "iPhone XS", "iPhone11,4": "iPhone XS Max", "iPhone11,6": "iPhone XS Max", "iPhone11,8": "iPhone XR",
        "iPhone12,1": "iPhone 11", "iPhone12,3": "iPhone 11 Pro", "iPhone12,5": "iPhone 11 Pro Max", "iPhone12,8": "iPhone SE",
        "iPhone13,1": "iPhone 12 mini", "iPhone13,2": "iPhone 12", "iPhone13,3": "iPhone 12 Pro", "iPhone13,4": "iPhone 12 Pro Max",
        "iPhone14,2": "iPhone 13 Pro", "iPhone14,3": "iPhone 13 Pro Max", "iPhone14,4": "iPhone 13 mini", "iPhone14,5": "iPhone 13",
        "iPhone14,6": "iPhone SE", "iPhone14,7": "iPhone 14", "iPhone14,8": "iPhone 14 Plus",
        "iPhone15,2": "iPhone 14 Pro", "iPhone15,3": "iPhone 14 Pro Max", "iPhone15,4": "iPhone 15", "iPhone15,5": "iPhone 15 Plus",
        "iPhone16,1": "iPhone 15 Pro", "iPhone16,2": "iPhone 15 Pro Max",
        "iPhone17,1": "iPhone 16 Pro", "iPhone17,2": "iPhone 16 Pro Max", "iPhone17,3": "iPhone 16", "iPhone17,4": "iPhone 16 Plus", "iPhone17,5": "iPhone 16e",
        "iPhone18,1": "iPhone 17 Pro", "iPhone18,2": "iPhone 17 Pro Max", "iPhone18,3": "iPhone 17", "iPhone18,4": "iPhone Air",
    ]
}
