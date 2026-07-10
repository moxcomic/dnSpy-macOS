import Foundation

/// Content-Length-framed JSON-RPC 2.0 client. Correlates responses by id (requests may interleave)
/// and dispatches inbound notifications to registered handlers via a background read loop.
actor JSONRPCConnection {
    private let input: FileHandle    // engine stdin  (we write)
    private let output: FileHandle   // engine stdout (we read)
    private var nextId = 1
    private var buffer = Data()
    // Continuations carry the serialized result JSON (Sendable) — error/result is resolved on the actor.
    private var pending: [Int: CheckedContinuation<Data, Error>] = [:]
    private var handlers: [String: @Sendable ([String: Any]) -> Void] = [:]

    init(input: FileHandle, output: FileHandle) {
        self.input = input
        self.output = output
        self.output.readabilityHandler = { [weak self] fh in
            let chunk = fh.availableData
            Task { await self?.ingest(chunk) }
        }
    }

    func register(_ method: String, handler: @escaping @Sendable ([String: Any]) -> Void) {
        handlers[method] = handler
    }

    func invoke<T: Decodable>(_ method: String, params: [Any] = [], as type: T.Type) async throws -> T {
        let id = nextId; nextId += 1
        var msg: [String: Any] = ["jsonrpc": "2.0", "id": id, "method": method]
        if !params.isEmpty { msg["params"] = params }
        let body = try JSONSerialization.data(withJSONObject: msg)
        try input.write(contentsOf: "Content-Length: \(body.count)\r\n\r\n".data(using: .utf8)!)
        try input.write(contentsOf: body)

        let data: Data = try await withCheckedThrowingContinuation { pending[id] = $0 }
        return try JSONDecoder().decode(T.self, from: data)
    }

    private func ingest(_ chunk: Data) {
        if chunk.isEmpty {   // engine closed the pipe → fail every waiter
            let err = NSError(domain: "engine", code: -2, userInfo: [NSLocalizedDescriptionKey: "engine closed the connection"])
            for (_, c) in pending { c.resume(throwing: err) }
            pending.removeAll(); output.readabilityHandler = nil
            return
        }
        buffer.append(chunk)
        while let msg = takeFramed() { dispatch(msg) }
    }

    private func dispatch(_ msg: [String: Any]) {
        if let id = msg["id"] as? Int, let cont = pending.removeValue(forKey: id) {
            if let error = msg["error"] as? [String: Any] {
                cont.resume(throwing: NSError(domain: "engine", code: (error["code"] as? Int) ?? -1,
                    userInfo: [NSLocalizedDescriptionKey: (error["message"] as? String) ?? "rpc error"]))
            } else {
                let resultObj = msg["result"] ?? NSNull()
                // `.fragmentsAllowed`: scalar results like "ok" would otherwise raise an NSException.
                if let data = try? JSONSerialization.data(withJSONObject: resultObj, options: [.fragmentsAllowed]) {
                    cont.resume(returning: data)
                } else {
                    cont.resume(throwing: NSError(domain: "engine", code: -4,
                        userInfo: [NSLocalizedDescriptionKey: "unserializable result"]))
                }
            }
        } else if let method = msg["method"] as? String {
            handlers[method]?(msg)
        }
    }

    private func takeFramed() -> [String: Any]? {
        guard let headerEnd = buffer.range(of: Data("\r\n\r\n".utf8)) else { return nil }
        let header = String(data: buffer.subdata(in: 0..<headerEnd.lowerBound), encoding: .utf8) ?? ""
        guard let lenLine = header.split(separator: "\r\n").first(where: { $0.hasPrefix("Content-Length:") }),
              let len = Int(lenLine.dropFirst("Content-Length:".count).trimmingCharacters(in: .whitespaces))
        else { buffer.removeAll(); return nil }
        let bodyStart = headerEnd.upperBound
        guard buffer.count - bodyStart >= len else { return nil }
        let body = buffer.subdata(in: bodyStart..<(bodyStart + len))
        buffer.removeSubrange(0..<(bodyStart + len))
        return (try? JSONSerialization.jsonObject(with: body)) as? [String: Any]
    }
}
