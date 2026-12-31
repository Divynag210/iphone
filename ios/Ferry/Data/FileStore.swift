import Foundation

/// The Ferry folder, the same one the Files app shows under On My iPhone.
final class FileStore {
    let root = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
    private let uploads = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0].appendingPathComponent("uploads", isDirectory: true)
    private let files = FileManager.default

    init() {
        try? files.createDirectory(at: uploads, withIntermediateDirectories: true)
        forgetOldUploads()
    }

    /// Turns a path from the PC into a place inside the Ferry folder, and never outside it.
    func resolve(_ path: String) throws -> URL {
        let parts = path.split(separator: "/").map(String.init)
        guard !parts.contains(where: { $0.hasPrefix(".") }) else { throw Refusal.gone }
        return parts.reduce(root) { $0.appendingPathComponent($1) }
    }

    func list(_ path: String) throws -> [[String: Any]] {
        let folder = try resolve(path)
        let keys: Set<URLResourceKey> = [.isDirectoryKey, .fileSizeKey, .contentModificationDateKey]
        guard let entries = try? files.contentsOfDirectory(at: folder, includingPropertiesForKeys: Array(keys), options: .skipsHiddenFiles) else { throw Refusal.gone }
        let rows: [(name: String, isFolder: Bool, size: Int, modified: Double)] = entries.map { url in
            let values = try? url.resourceValues(forKeys: keys)
            return (url.plainName, values?.isDirectory ?? false, values?.fileSize ?? 0, values?.contentModificationDate?.timeIntervalSince1970 ?? 0)
        }
        let sorted = rows.sorted { a, b in
            if a.isFolder != b.isFolder { return a.isFolder }
            return a.name.localizedStandardCompare(b.name) == .orderedAscending
        }
        return sorted.map { ["name": $0.name, "folder": $0.isFolder, "size": $0.size, "modified": $0.modified] }
    }

    // Uploads are collected under their id first, so one that was cut off can continue.

    func beginUpload(_ id: String, size: Int64) throws -> PartFile {
        let safe = id.filter { $0.isLetter || $0.isNumber }
        guard !safe.isEmpty else { throw Refusal.gone }
        let place = uploads.appendingPathComponent(safe + ".part")
        var part = try PartFile(place)
        if part.length > size { // The file on the PC is a different one by now.
            part.close()
            try files.removeItem(at: place)
            part = try PartFile(place)
        }
        let free = (try? root.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]))?.volumeAvailableCapacityForImportantUsage ?? .max
        if size - part.length > free - 100_000_000 {
            part.close()
            throw Refusal(code: "space", message: "There is not enough space on the iPhone for this file.")
        }
        return part
    }

    /// Moves a finished upload into the Ferry folder. Returns the name it got.
    func keep(_ part: URL, name: String, folder: String, modified: Date) throws -> String {
        let target = try resolve(folder)
        try files.createDirectory(at: target, withIntermediateDirectories: true)
        var clean = name.replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: ":", with: "_")
        while clean.hasPrefix(".") { clean.removeFirst() }
        if clean.isEmpty { clean = "file" }

        let stem = (clean as NSString).deletingPathExtension, ending = (clean as NSString).pathExtension
        var url = target.appendingPathComponent(clean)
        var number = 2
        while files.fileExists(atPath: url.path) {
            url = target.appendingPathComponent("\(stem) \(number)" + (ending.isEmpty ? "" : ".\(ending)"))
            number += 1
        }
        try files.moveItem(at: part, to: url)
        try? files.setAttributes([.modificationDate: modified], ofItemAtPath: url.path)
        return url.plainName
    }

    private func forgetOldUploads() {
        let old = Date().addingTimeInterval(-24 * 3600)
        for url in (try? files.contentsOfDirectory(at: uploads, includingPropertiesForKeys: [.contentModificationDateKey])) ?? [] {
            let modified = (try? url.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate
            if (modified ?? .distantPast) < old { try? files.removeItem(at: url) }
        }
    }
}

extension URL {
    /// The file name with one character for "ü", as Windows writes it. iOS stores a "u" and separate dots.
    var plainName: String { lastPathComponent.precomposedStringWithCanonicalMapping }
}

/// An upload on its way in.
final class PartFile {
    let url: URL
    private(set) var length: Int64
    private var handle: FileHandle?

    init(_ url: URL) throws {
        self.url = url
        if !FileManager.default.fileExists(atPath: url.path) { FileManager.default.createFile(atPath: url.path, contents: nil) }
        let handle = try FileHandle(forWritingTo: url)
        length = Int64(try handle.seekToEnd())
        self.handle = handle
    }

    func append(_ data: Data) throws {
        try handle?.write(contentsOf: data)
        length += Int64(data.count)
    }

    func close() {
        try? handle?.close()
        handle = nil
    }
}

/// A file on disk.
struct FileSource: ReadSource {
    let url: URL
    let name: String
    let size: Int64
    let created: Double
    let modified: Double

    init(_ url: URL) throws {
        let values = try? url.resourceValues(forKeys: [.fileSizeKey, .isRegularFileKey, .creationDateKey, .contentModificationDateKey])
        guard let values, values.isRegularFile == true else { throw Refusal.gone }
        self.url = url
        name = url.plainName
        size = Int64(values.fileSize ?? 0)
        modified = (values.contentModificationDate ?? Date()).timeIntervalSince1970
        created = (values.creationDate ?? values.contentModificationDate ?? Date()).timeIntervalSince1970
    }

    func stream(from offset: Int64, to sink: (Data) async throws -> Void) async throws -> Int64 {
        guard let handle = try? FileHandle(forReadingFrom: url) else { throw Refusal.gone }
        defer { try? handle.close() }
        try handle.seek(toOffset: UInt64(max(0, offset)))
        var total = offset
        while let chunk = try autoreleasepool(invoking: { try handle.read(upToCount: SecureChannel.chunk) }), !chunk.isEmpty {
            try await sink(chunk)
            total += Int64(chunk.count)
        }
        return total
    }
}

/// What the person chose to send to the PC. Items wait here until the PC confirms them.
final class Outbox {
    struct Item {
        let id: String
        let name: String
        let size: Int64
        let open: () async throws -> ReadSource
        let release: () -> Void
    }

    /// Copies made by the photo picker. Nothing in here outlives the app.
    static let copies = FileManager.default.temporaryDirectory.appendingPathComponent("outbox", isDirectory: true)

    private let lock = NSLock()
    private var items: [Item] = []

    init() { try? FileManager.default.removeItem(at: Self.copies) }

    var all: [Item] { lock.withLock { items } }

    func find(_ id: String) -> Item? { lock.withLock { items.first { $0.id == id } } }

    func add(_ new: [Item]) { lock.withLock { items.append(contentsOf: new) } }

    func remove(_ id: String) {
        let gone: Item? = lock.withLock {
            guard let index = items.firstIndex(where: { $0.id == id }) else { return nil }
            return items.remove(at: index)
        }
        gone?.release()
    }

    /// A file from another app, which iOS lends until `release`, or a copy that is deleted then.
    static func item(for url: URL, isCopy: Bool = false) -> Item? {
        let isLent = !isCopy && url.startAccessingSecurityScopedResource()
        let release = {
            if isLent { url.stopAccessingSecurityScopedResource() }
            if isCopy { try? FileManager.default.removeItem(at: url.deletingLastPathComponent()) }
        }
        guard let source = try? FileSource(url) else {
            release()
            return nil
        }
        return Item(id: UUID().uuidString, name: source.name, size: source.size, open: { try await Self.download(url) }, release: release)
    }

    /// Makes sure a file from iCloud Drive or another provider is really on the phone.
    private static func download(_ url: URL) async throws -> ReadSource {
        try await withCheckedThrowingContinuation { (done: CheckedContinuation<ReadSource, Error>) in
            DispatchQueue.global(qos: .userInitiated).async {
                var problem: NSError?
                var result: Result<ReadSource, Error> = .failure(Refusal.gone)
                NSFileCoordinator().coordinate(readingItemAt: url, options: .withoutChanges, error: &problem) { ready in
                    result = Result { try FileSource(ready) }
                }
                done.resume(with: result)
            }
        }
    }
}
