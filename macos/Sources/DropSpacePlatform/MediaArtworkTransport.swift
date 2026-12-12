import Foundation
import DropSpaceCore
import DropSpaceInfrastructure

private final class MediaArtworkRedirects: NSObject, URLSessionTaskDelegate, Sendable {
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}

/// Accept only the artwork URL published by a selected player. No search API,
/// cookies, account headers, URL cache, or persistent image files.
actor MediaArtworkTransport {
    private let budget: DownloadBudget
    private let session: URLSession
    init(budget: DownloadBudget) {
        self.budget = budget
        let options = URLSessionConfiguration.ephemeral
        options.httpCookieStorage = nil; options.urlCache = nil; options.urlCredentialStorage = nil
        options.timeoutIntervalForRequest = 5; options.timeoutIntervalForResource = 8
        session = URLSession(configuration: options, delegate: MediaArtworkRedirects(), delegateQueue: nil)
    }

    func fetch(_ url: URL, player: String) async throws -> NativeMediaArtwork? {
        guard let source = PlayerArtworkSource.url(url, player: player) else { return nil }
        let connection = try await budget.connections.acquire(deadline: .now.advanced(by: .seconds(2)))
        do {
            let data = try await withThrowingTaskGroup(of: Data.self) { group in
                group.addTask { try await self.bytes(from: source) }
                group.addTask { try await Task.sleep(for: .seconds(8)); throw URLError(.timedOut) }
                defer { group.cancelAll() }
                return try await group.next()!
            }
            await budget.connections.release(connection)
            return Task.isCancelled ? nil : NativeMediaArtwork.decode(data)
        } catch {
            await budget.connections.release(connection)
            throw error
        }
    }
    private func bytes(from source: URL) async throws -> Data {
        let (stream, response) = try await session.bytes(from: source)
        defer { stream.task.cancel() }
        let limit = 4 * 1024 * 1024
        guard let http = response as? HTTPURLResponse, http.statusCode == 200,
              response.expectedContentLength <= Int64(limit) else { throw URLError(.badServerResponse) }
        var bytes = Data(), charged = 0
        for try await byte in stream {
            guard bytes.count < limit else { throw URLError(.dataLengthExceedsMaximum) }
            bytes.append(byte)
            if bytes.count - charged == 16_384 {
                try await budget.bandwidth.consume(bytes.count - charged)
                charged = bytes.count
            }
        }
        try await budget.bandwidth.consume(bytes.count - charged)
        return bytes
    }
}
