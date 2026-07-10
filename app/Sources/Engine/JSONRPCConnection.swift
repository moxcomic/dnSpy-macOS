import Foundation

/// Content-Length-framed JSON-RPC 2.0 client. A single ordered reader (the readabilityHandler feeds an
/// AsyncStream consumed by one sequential task) frames messages, correlates responses by id (requests may
/// interleave), and dispatches inbound notifications. Closing fails all waiters and rejects new calls.
actor JSONRPCConnection {
    private let input: FileHandle    // engine stdin  (we write)
    private let output: FileHandle   // engine stdout (we read)
    private var nextId = 1
    private var buffer = Data()
    private var pending: [Int: CheckedContinuation<Data, Error>] = [:]
    private var handlers: [String: @Sendable ([String: Any]) -> Void] = [:]
    private var closed = false
    private let sink: AsyncStream<Data>.Continuation

    init(input: FileHandle, output: FileHandle) {
        self.input = input
        self.output = output
        let (stream, sink) = AsyncStream<Data>.makeStream(of: Data.self)
        self.sink = sink
        output.readabilityHandler = { fh in sink.yield(fh.availableData) }
        Task { for await chunk in stream { await self.ingest(chunk) } }   // one ordered consumer
    }

    func register(_ method: String, handler: @escaping @Sendable ([String: Any]) -> Void) {
        handlers[method] = handler
    }

    func invoke<T: Decodable>(_ method: String, params: [Any] = [], as type: T.Type) async throws -> T {
        guard !closed else {
            throw NSError(domain: "engine", code: -2, userInfo: [NSLocalizedDescriptionKey: "connection closed"])
        }
        let id = nextId; nextId += 1
        var msg: [String: Any] = ["jsonrpc": "2.0", "id": id, "method": method]
        if !params.isEmpty { msg["params"] = params }
        let body = try JSONSerialization.data(withJSONObject: msg)
        try input.write(contentsOf: "Content-Length: \(body.count)\r\n\r\n".data(using: .utf8)!)
        try input.write(contentsOf: body)

        let data: Data = try await withCheckedThrowingContinuation { pending[id] = $0 }
        return try JSONDecoder().decode(T.self, from: data)
    }

    private enum Take { case message([String: Any]); case incomplete; case skip; case fatal }

    private func ingest(_ chunk: Data) {
        if chunk.isEmpty {
            closeWith(NSError(domain: "engine", code: -2, userInfo: [NSLocalizedDescriptionKey: "engine closed the connection"]))
            return
        }
        buffer.append(chunk)
        loop: while true {
            switch takeFramed() {
            case .message(let m): dispatch(m)
            case .skip: continue
            case .incomplete: break loop
            case .fatal:
                closeWith(NSError(domain: "engine", code: -3, userInfo: [NSLocalizedDescriptionKey: "malformed frame; connection desynced"]))
                break loop
            }
        }
    }

    private func dispatch(_ msg: [String: Any]) {
        if let id = msg["id"] as? Int, let cont = pending.removeValue(forKey: id) {
            if let error = msg["error"] as? [String: Any] {
                cont.resume(throwing: NSError(domain: "engine", code: (error["code"] as? Int) ?? -1,
                    userInfo: [NSLocalizedDescriptionKey: (error["message"] as? String) ?? "rpc error"]))
            } else if let data = try? JSONSerialization.data(withJSONObject: msg["result"] ?? NSNull(), options: [.fragmentsAllowed]) {
                // `.fragmentsAllowed`: scalar results like "ok" would otherwise raise an NSException.
                cont.resume(returning: data)
            } else {
                cont.resume(throwing: NSError(domain: "engine", code: -4, userInfo: [NSLocalizedDescriptionKey: "unserializable result"]))
            }
        } else if let method = msg["method"] as? String {
            handlers[method]?(msg)   // notification (an unmatched server-initiated request is dropped by design in M2a)
        }
    }

    private func closeWith(_ err: Error) {
        guard !closed else { return }
        closed = true
        for (_, c) in pending { c.resume(throwing: err) }
        pending.removeAll()
        output.readabilityHandler = nil
        sink.finish()
    }

    private func takeFramed() -> Take {
        guard let headerEnd = buffer.range(of: Data("\r\n\r\n".utf8)) else { return .incomplete }
        let header = String(data: buffer.subdata(in: 0..<headerEnd.lowerBound), encoding: .utf8) ?? ""
        guard let lenLine = header.split(separator: "\r\n").first(where: { $0.hasPrefix("Content-Length:") }),
              let len = Int(lenLine.dropFirst("Content-Length:".count).trimmingCharacters(in: .whitespaces))
        else { return .fatal }   // complete header but no valid Content-Length → unrecoverable desync
        let bodyStart = headerEnd.upperBound
        guard buffer.count - bodyStart >= len else { return .incomplete }
        let body = buffer.subdata(in: bodyStart..<(bodyStart + len))
        buffer.removeSubrange(0..<(bodyStart + len))
        if let obj = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] { return .message(obj) }
        return .skip   // consumed a frame whose body wasn't a JSON object; keep draining
    }
}
