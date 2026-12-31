import ImageIO
import Photos
import UIKit
import UniformTypeIdentifiers

/// Something whose bytes can be sent to the PC, from any starting point.
protocol ReadSource {
    var name: String { get }
    /// -1 when it is not known in advance.
    var size: Int64 { get }
    var created: Double { get }
    var modified: Double { get }
    /// Hands out the bytes in order and returns the size of the whole file.
    func stream(from offset: Int64, to sink: (Data) async throws -> Void) async throws -> Int64
}

/// The photo library: lists it, reads originals, saves what the PC sends.
final class PhotoStore: NSObject, PHPhotoLibraryChangeObserver {
    enum Access: String {
        case full, limited, denied, ask
    }

    static var access: Access {
        switch PHPhotoLibrary.authorizationStatus(for: .readWrite) {
        case .authorized: return .full
        case .limited: return .limited
        case .notDetermined: return .ask
        default: return .denied
        }
    }

    var onChange: (() -> Void)?
    private let lock = NSLock()
    private var library: PHFetchResult<PHAsset>?
    private var isObserving = false

    // Listing

    func page(offset: Int, limit: Int) async -> [String: Any] {
        if Self.access == .ask { _ = await PHPhotoLibrary.requestAuthorization(for: .readWrite) }
        guard Self.access == .full || Self.access == .limited else { return ["total": 0, "items": [Any]()] }
        let result: PHFetchResult<PHAsset> = lock.withLock {
            if !isObserving {
                isObserving = true
                PHPhotoLibrary.shared().register(self)
            }
            if offset == 0 || library == nil { library = Self.fetch() }
            return library!
        }
        let start = min(max(0, offset), result.count)
        let end = min(start + max(0, limit), result.count)
        var items: [[String: Any]] = []
        for index in start..<end {
            let asset = result.object(at: index)
            let kind = asset.mediaType == .video ? "video" : asset.mediaSubtypes.contains(.photoLive) ? "live" : "photo"
            items.append([
                "id": asset.localIdentifier, "kind": kind, "taken": asset.creationDate?.timeIntervalSince1970 ?? 0,
                "width": asset.pixelWidth, "height": asset.pixelHeight, "seconds": asset.duration,
            ])
        }
        return ["total": result.count, "items": items]
    }

    private static func fetch() -> PHFetchResult<PHAsset> {
        let options = PHFetchOptions()
        options.sortDescriptors = [NSSortDescriptor(key: "creationDate", ascending: false)]
        options.predicate = NSPredicate(format: "mediaType == %d OR mediaType == %d", PHAssetMediaType.image.rawValue, PHAssetMediaType.video.rawValue)
        return PHAsset.fetchAssets(with: options)
    }

    func photoLibraryDidChange(_ change: PHChange) {
        let matters: Bool = lock.withLock {
            guard let library, let details = change.changeDetails(for: library) else { return false }
            self.library = details.fetchResultAfterChanges
            guard details.hasIncrementalChanges else { return true }
            return !(details.insertedIndexes ?? []).isEmpty || !(details.removedIndexes ?? []).isEmpty
        }
        if matters { onChange?() }
    }

    static func asset(_ id: String) -> PHAsset? {
        PHAsset.fetchAssets(withLocalIdentifiers: [id], options: nil).firstObject
    }

    func thumbnail(_ id: String, px: Int) async throws -> Data {
        guard let asset = Self.asset(id) else { throw Refusal.gone }
        let options = PHImageRequestOptions()
        options.deliveryMode = .highQualityFormat // Calls back exactly once.
        options.resizeMode = .fast
        options.isNetworkAccessAllowed = true
        let size = CGSize(width: px, height: px)
        let image: UIImage? = await withCheckedContinuation { done in
            PHImageManager.default().requestImage(for: asset, targetSize: size, contentMode: .aspectFill, options: options) { image, _ in
                done.resume(returning: image)
            }
        }
        guard let data = image?.jpegData(compressionQuality: 0.75) else {
            throw Refusal(code: "nopreview", message: "There is no preview for this item.")
        }
        return data
    }

    // Reading originals

    /// The file behind a photo: the edited version when there is one, under the name it got from the camera.
    private static func source(of asset: PHAsset, motion: Bool) -> PhotoSource? {
        let resources = PHAssetResource.assetResources(for: asset)
        func first(_ kinds: PHAssetResourceType...) -> PHAssetResource? {
            for kind in kinds {
                if let match = resources.first(where: { $0.type == kind }) { return match }
            }
            return nil
        }

        let original = first(.photo, .video) ?? resources.first
        let chosen: PHAssetResource?
        if motion {
            chosen = first(.fullSizePairedVideo, .pairedVideo)
        } else if asset.mediaType == .video {
            chosen = first(.fullSizeVideo, .video)
        } else {
            chosen = first(.fullSizePhoto, .photo)
        }
        guard let original, let chosen else { return nil }

        var name = original.originalFilename
        if chosen != original {
            let ending = (chosen.originalFilename as NSString).pathExtension.uppercased()
            name = (name as NSString).deletingPathExtension + "." + (ending.isEmpty ? "MOV" : ending)
        }
        let taken = (asset.creationDate ?? Date()).timeIntervalSince1970
        return PhotoSource(resource: chosen, name: name, created: taken, modified: taken)
    }

    /// For a photo picked on this phone. Nil when Ferry may not read it.
    func outboxItem(_ id: String) async -> Outbox.Item? {
        guard Self.access == .full || Self.access == .limited, let asset = Self.asset(id), let source = Self.source(of: asset, motion: false) else { return nil }
        return Outbox.Item(id: UUID().uuidString, name: source.name, size: source.size, open: { source }, release: {})
    }

    func open(_ id: String, motion: Bool, jpeg: Bool) async throws -> ReadSource {
        guard let asset = Self.asset(id), let source = Self.source(of: asset, motion: motion) else { throw Refusal.gone }
        let type = UTType(source.resource.uniformTypeIdentifier)
        guard jpeg, !motion, type?.conforms(to: .heic) == true || type?.conforms(to: .heif) == true else { return source }
        var whole = Data()
        _ = try await source.stream(from: 0) { whole.append($0) }
        let converted = try Self.jpeg(from: whole)
        return DataSource(data: converted, name: (source.name as NSString).deletingPathExtension + ".JPG", created: source.created, modified: source.modified)
    }

    /// Converts without losing the date, place and camera details.
    private static func jpeg(from data: Data) throws -> Data {
        let output = NSMutableData()
        guard let source = CGImageSourceCreateWithData(data as CFData, nil),
              let target = CGImageDestinationCreateWithData(output, UTType.jpeg.identifier as CFString, 1, nil)
        else { throw Refusal(code: "convert", message: "This photo could not be converted to JPEG.") }
        let options = [kCGImageDestinationLossyCompressionQuality: 0.92] as CFDictionary
        CGImageDestinationAddImageFromSource(target, source, CGImageSourceGetPrimaryImageIndex(source), options)
        guard CGImageDestinationFinalize(target) else { throw Refusal(code: "convert", message: "This photo could not be converted to JPEG.") }
        return output as Data
    }

    // Saving

    /// Adds a file to Photos. Returns false when that is not possible, so it can go to Files instead.
    func save(_ part: URL, name: String) async -> Bool {
        var status = PHPhotoLibrary.authorizationStatus(for: .addOnly)
        if status == .notDetermined { status = await PHPhotoLibrary.requestAuthorization(for: .addOnly) }
        guard status == .authorized || status == .limited else { return false }
        guard let type = UTType(filenameExtension: (name as NSString).pathExtension) else { return false }
        let isVideo = type.conforms(to: .movie)
        guard isVideo || type.conforms(to: .image) else { return false }

        // Photos looks at the file name to recognise the format.
        let named = part.deletingLastPathComponent().appendingPathComponent(UUID().uuidString + "." + (name as NSString).pathExtension)
        do {
            try FileManager.default.moveItem(at: part, to: named)
        } catch {
            return false
        }
        do {
            try await PHPhotoLibrary.shared().performChanges {
                let options = PHAssetResourceCreationOptions()
                options.originalFilename = name
                PHAssetCreationRequest.forAsset().addResource(with: isVideo ? .video : .photo, fileURL: named, options: options)
            }
            try? FileManager.default.removeItem(at: named)
            return true
        } catch {
            try? FileManager.default.moveItem(at: named, to: part)
            return false
        }
    }
}

/// An original from the photo library, fetched from iCloud when it is not on the phone.
struct PhotoSource: ReadSource {
    let resource: PHAssetResource
    let name: String
    let created: Double
    let modified: Double

    var size: Int64 {
        guard resource.responds(to: Selector(("fileSize"))), let number = resource.value(forKey: "fileSize") as? NSNumber else { return -1 }
        return number.int64Value
    }

    func stream(from offset: Int64, to sink: (Data) async throws -> Void) async throws -> Int64 {
        let pump = Pump(resource)
        defer { pump.stop() }
        var total: Int64 = 0
        for try await block in pump.blocks {
            let start = total
            total += Int64(block.count)
            var rest = block
            if start < offset { rest = rest.dropFirst(Int(min(offset - start, Int64(block.count)))) }
            while !rest.isEmpty {
                let piece = rest.prefix(SecureChannel.chunk)
                try await sink(piece)
                rest = rest.dropFirst(piece.count)
            }
            pump.consumed()
        }
        return total
    }

    /// Photos pushes data as fast as it can read. This makes it wait for the network, so a long
    /// video does not pile up in memory.
    private final class Pump {
        let blocks: AsyncThrowingStream<Data, Error>
        private let feed: AsyncThrowingStream<Data, Error>.Continuation
        private let room = DispatchSemaphore(value: 0)
        private let lock = NSLock()
        private var isStopped = false
        private var request = PHInvalidAssetResourceDataRequestID

        init(_ resource: PHAssetResource) {
            let made = AsyncThrowingStream.makeStream(of: Data.self, throwing: Error.self)
            blocks = made.stream
            feed = made.continuation
            for _ in 0..<4 { room.signal() }
            let options = PHAssetResourceRequestOptions()
            options.isNetworkAccessAllowed = true
            request = PHAssetResourceManager.default().requestData(for: resource, options: options) { [weak self] data in
                guard let self, !self.lock.withLock({ self.isStopped }) else { return }
                self.room.wait()
                self.feed.yield(data)
            } completionHandler: { [weak self] error in
                if error == nil {
                    self?.feed.finish()
                } else {
                    self?.feed.finish(throwing: Refusal(code: "photo", message: "The iPhone could not read this item. If it is in iCloud, check the phone's internet connection."))
                }
            }
        }

        func consumed() { room.signal() }

        func stop() {
            lock.withLock { isStopped = true }
            PHAssetResourceManager.default().cancelDataRequest(request)
            for _ in 0..<64 { room.signal() } // Lets go of a block that is still waiting.
        }
    }
}

/// Bytes that are already in memory.
struct DataSource: ReadSource {
    let data: Data
    let name: String
    let created: Double
    let modified: Double
    var size: Int64 { Int64(data.count) }

    func stream(from offset: Int64, to sink: (Data) async throws -> Void) async throws -> Int64 {
        var at = min(max(0, Int(offset)), data.count)
        while at < data.count {
            let end = min(at + SecureChannel.chunk, data.count)
            try await sink(data.subdata(in: at..<end))
            at = end
        }
        return size
    }
}
