import Foundation
import Darwin
import DropSpaceCore

private final class NoRedirect: NSObject,URLSessionTaskDelegate,Sendable {
    func urlSession(_ session: URLSession,task: URLSessionTask,willPerformHTTPRedirection response: HTTPURLResponse,newRequest request: URLRequest,completionHandler: @escaping @Sendable (URLRequest?) -> Void) { completionHandler(nil) }
}
public actor HTTPDownloader {
    public let budget: DownloadBudget
    private let session: URLSession
    private let delegate = NoRedirect()
    private let userAgent: String?
    public init(budget: DownloadBudget, requestTimeout: TimeInterval = 30, userAgent: String? = nil) {
        self.budget = budget
        self.userAgent = userAgent
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpCookieStorage = nil; configuration.urlCredentialStorage = nil; configuration.urlCache = nil
        configuration.timeoutIntervalForRequest = requestTimeout
        // Resource duration is distinct from idle time. Do not impose the old
        // one-hour cutoff on a model whose owner permits a two-hour transfer.
        // URLSession retains its documented seven-day resource ceiling; owners
        // separately enforce component deadlines and cancellation.
        configuration.httpMaximumConnectionsPerHost = 256 // The shared permit pool is the live ceiling.
        session = URLSession(configuration:configuration,delegate:delegate,delegateQueue:nil)
    }
    public func download(source: URL, staging: URL, expectedBytes: Int64? = nil, sha256: String? = nil,
                         maximumBytes: Int64? = nil, userFile: Bool = false,
                         trusted: @escaping @Sendable (URL) -> Bool = { ["http","https"].contains($0.scheme?.lowercased() ?? "") },
                         metrics: @escaping @Sendable (DownloadMetrics) async -> Void = { _ in },
                         progress: @escaping @Sendable (Int64,Int64?) async -> Void = { _,_ in }) async throws {
        try await transfer(source: source, staging: staging, region: nil, expected: expectedBytes, sha256: sha256,
                           maximum: maximumBytes, userFile: userFile, trusted: trusted, metrics: metrics, progress: progress)
    }

    func downloadModelPart(_ part: AIModelAsset, staging: URL, into region: DownloadRegion,
                           metrics: @escaping @Sendable (DownloadMetrics) async -> Void) async throws {
        try await transfer(source: part.url, staging: staging, region: region, expected: part.bytes, sha256: part.sha256,
                           maximum: part.bytes, userFile: false, trusted: AIModelCatalog.trusted, metrics: metrics, progress: { _, _ in })
    }

    private func transfer(source: URL, staging: URL, region: DownloadRegion?, expected: Int64?, sha256: String?,
                          maximum: Int64?, userFile: Bool, trusted: @escaping @Sendable (URL) -> Bool,
                          metrics: @escaping @Sendable (DownloadMetrics) async -> Void,
                          progress: @escaping @Sendable (Int64,Int64?) async -> Void) async throws {
        guard trusted(source), source.user == nil, source.password == nil else { throw DropSpaceError.invalid("Untrusted download source") }
        if let maximum, maximum <= 0 || (expected ?? 0) > maximum { throw DropSpaceError.invalid("Download size limit") }
        if let expected, expected < 0 { throw DropSpaceError.invalid("Download expected size") }
        if let sha256, !DownloadIntegrity.validSHA256(sha256) { throw DropSpaceError.invalid("Download SHA-256") }
        try FileManager.default.createDirectory(at: staging.deletingLastPathComponent(), withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let files = try DownloadFiles(staging: staging)
        try files.write(DownloadIntent(identity: Digests.sha256(Data(source.absoluteString.utf8)), expectedBytes: expected,
                                       sha256: sha256, maximumBytes: maximum), to: files.staging.appendingPathExtension("request.json"))
        let observation = DownloadObservation(sink: metrics)
        await observation.stage(.queued)
        let lease = try await budget.transfers.acquire(deadline: .now.advanced(by: .seconds(30 * 60)))
        do {
            try Task.checkCancellation()
            var verified = false
            // A completed partial left by a shutdown is reusable only against
            // an independent size and digest from its trusted owner.
            if let expected, let sha256, try files.size(files.staging) == expected {
                await observation.stage(.verifying)
                verified = try await verify(files.staging, region: region, hash: sha256, importing: region != nil)
                if verified {
                    await observation.bytes(expected, total: expected); await progress(expected, expected)
                } else { try DownloadStaging.clean(files.staging) }
            }
            if !verified {
                let parallel = ParallelHTTPDownload(engine: self, budget: budget, observation: observation, userFile: userFile)
                if try await !parallel.download(source: source, files: files, expected: expected, maximum: maximum,
                                                region: region, trusted: trusted, progress: progress) {
                    try await DownloadRetry.run(retrying: { attempt in await observation.stage(.retryWaiting, attempt: attempt) }) {
                        try await self.once(source: source, files: files, region: region, expected: expected, maximum: maximum,
                                            trusted: trusted, observation: observation, progress: progress)
                    }
                }
                if let sha256 {
                    await observation.stage(.verifying)
                    guard try await verify(files.staging, region: region, hash: sha256) else {
                        try DownloadStaging.clean(files.staging)
                        throw DropSpaceError.invalid("Downloaded file checksum mismatch")
                    }
                }
            }
            try Task.checkCancellation()
            await observation.finish(completed: true); await budget.transfers.release(lease)
        } catch {
            await observation.finish(completed: false); await budget.transfers.release(lease); throw error
        }
    }

    private func verify(_ file: URL, region: DownloadRegion?, hash: String, importing: Bool = false) async throws -> Bool {
        let task = Task.detached(priority: .utility) {
            if let region { return try region.verify(hash: hash, importing: importing ? file : nil) }
            return try Digests.sha256(file: file).caseInsensitiveCompare(hash) == .orderedSame
        }
        return try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
    }

    private func once(source: URL, files: DownloadFiles, region: DownloadRegion?, expected: Int64?, maximum: Int64?,
                      trusted: @escaping @Sendable (URL) -> Bool, observation: DownloadObservation,
                      progress: @escaping @Sendable (Int64,Int64?) async -> Void) async throws {
        let identity = Digests.sha256(Data(source.absoluteString.utf8))
        let meta = files.staging.appendingPathExtension("resume.json")
        var offset: Int64 = 0, metadata: HTTPResumeMetadata?
        if region == nil, let bytes = try files.read(meta), let saved = try? JSONDecoder().decode(HTTPResumeMetadata.self, from: bytes),
           saved.identity == identity, HTTPResumeMetadata.strongETag(saved.etag) != nil,
           let size = try files.size(files.staging), size > 0, size < (saved.length ?? .max) {
            metadata = saved; offset = size
        }
        await observation.stage(.waitingConnection)
        let connection = try await budget.connections.acquire()
        await observation.connected(1); await observation.stage(.connecting)
        do {
            var response = try await request(source: source, offset: offset, etag: metadata?.etag, trusted: trusted)
            if offset > 0 && (response.1.statusCode == 416 || response.1.statusCode == 206 &&
                !(metadata?.accepts(offset: offset, etag: response.1.value(forHTTPHeaderField: "ETag"),
                    contentRange: response.1.value(forHTTPHeaderField: "Content-Range"), contentLength: length(response.1)) ?? false)) {
                response.0.task.cancel(); offset = 0
                response = try await request(source: source, offset: 0, etag: nil, trusted: trusted)
            }
            defer { response.0.task.cancel() }
            if response.1.statusCode == 200 { offset = 0 }
            else if response.1.statusCode != 206 || offset == 0 { throw DownloadHTTPFailure(response.1) }
            try await saveBody(response.0, response: response.1, source: source, offset: offset, files: files, region: region,
                               expected: expected, maximum: maximum, observation: observation, progress: progress)
            await observation.connected(-1); await budget.connections.release(connection)
        } catch { await observation.connected(-1); await budget.connections.release(connection); throw error }
    }

    func saveBody(_ stream: URLSession.AsyncBytes, response: HTTPURLResponse, source: URL, offset: Int64,
                  files: DownloadFiles, region: DownloadRegion?, expected: Int64?, maximum: Int64?,
                  observation: DownloadObservation, progress: @escaping @Sendable (Int64, Int64?) async -> Void) async throws {
        if let encoding = response.value(forHTTPHeaderField: "Content-Encoding"), encoding.lowercased() != "identity" {
            throw DropSpaceError.invalid("Encoded download response")
        }
        let header = response.value(forHTTPHeaderField: "Content-Range")
        if offset == 0 && header != nil { throw DropSpaceError.invalid("Unexpected content range") }
        let declared = offset > 0 ? HTTPContentRange(header)?.length : length(response)
        if let declared, declared < offset || expected.map({ $0 != declared }) == true { throw DropSpaceError.invalid("Unexpected download size") }
        let total = declared ?? expected
        if let maximum, (total ?? 0) > maximum || offset > maximum { throw DropSpaceError.limit("Download size limit") }
        try files.cleanRanges()
        let handle: FileHandle
        if let region {
            handle = try region.openForWriting()
        } else {
            if let total { try files.requireSpace(total - offset) }
            handle = try files.open(files.staging, append: offset > 0)
            if offset > 0, try handle.seekToEnd() != UInt64(offset) { throw DropSpaceError.invalid("Download prefix changed") }
        }
        defer { try? handle.close() }
        if offset == 0 {
            let meta = files.staging.appendingPathExtension("resume.json")
            if region == nil, let tag = HTTPResumeMetadata.strongETag(response.value(forHTTPHeaderField: "ETag")) {
                try files.write(HTTPResumeMetadata(identity: Digests.sha256(Data(source.absoluteString.utf8)), etag: tag, length: total), to: meta)
            } else { try files.remove(meta) }
        }
        var buffer = Data(); buffer.reserveCapacity(131072)
        var received = offset; var lastReport = ContinuousClock.now
        await observation.begin(bytes: received, total: total); await progress(received, total)
        do {
            for try await byte in stream {
                buffer.append(byte)
                if buffer.count >= 131072 {
                    try Task.checkCancellation(); try bounds(received: received, count: buffer.count, total: total, maximum: maximum)
                    try await budget.bandwidth.consume(buffer.count)
                    try handle.write(contentsOf: buffer); received += Int64(buffer.count); buffer.removeAll(keepingCapacity: true)
                    await observation.bytes(received, total: total)
                    if lastReport.duration(to: .now) >= .milliseconds(100) { await progress(received, total); lastReport = .now }
                }
            }
            if !buffer.isEmpty {
                try bounds(received: received, count: buffer.count, total: total, maximum: maximum)
                try await budget.bandwidth.consume(buffer.count)
                try handle.write(contentsOf: buffer); received += Int64(buffer.count)
            }
            try handle.synchronize(); try Task.checkCancellation()
            if let total, total != received { throw URLError(.networkConnectionLost) }
            await observation.bytes(received, total: received); await progress(received, received)
        } catch { await observation.bytes(received, total: total); await progress(received, total); throw error }
    }
    func request(source: URL,offset: Int64,etag: String?,end: Int64? = nil,trusted: @escaping @Sendable (URL)->Bool) async throws -> (URLSession.AsyncBytes,HTTPURLResponse) {
        var url = source
        for _ in 0..<6 {
            try Task.checkCancellation()
            guard trusted(url),url.user == nil,url.password == nil,["http","https"].contains(url.scheme?.lowercased() ?? ""),url.host != nil else { throw DropSpaceError.invalid("Untrusted download destination") }
            var request = URLRequest(url:url); request.setValue("identity",forHTTPHeaderField:"Accept-Encoding")
            if let userAgent { request.setValue(userAgent, forHTTPHeaderField: "User-Agent") }
            if offset > 0 || end != nil { request.setValue("bytes=\(offset)-\(end.map(String.init) ?? "")",forHTTPHeaderField:"Range"); if let etag { request.setValue(etag,forHTTPHeaderField:"If-Range") } }
            let (bytes,response) = try await session.bytes(for:request)
            guard let http = response as? HTTPURLResponse else { bytes.task.cancel(); throw DropSpaceError.invalid("Non-HTTP download response") }
            if [301,302,303,307,308].contains(http.statusCode) {
                bytes.task.cancel()
                guard let location = http.value(forHTTPHeaderField:"Location"),let next = URL(string:location,relativeTo:url)?.absoluteURL else { throw DropSpaceError.invalid("Missing download redirect") }
                url = next; continue
            }
            return (bytes,http)
        }
        throw DropSpaceError.invalid("Too many download redirects")
    }
    private func length(_ response: HTTPURLResponse) -> Int64? { response.value(forHTTPHeaderField:"Content-Length").flatMap(Int64.init) }
    private func bounds(received: Int64,count: Int,total: Int64?,maximum: Int64?) throws {
        if let total,Int64(count) > total-received { throw DropSpaceError.limit("Download exceeds declared length") }
        if let maximum,Int64(count) > maximum-received { throw DropSpaceError.limit("Download exceeds allowed size") }
    }
}
