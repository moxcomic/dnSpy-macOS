import Foundation

/// Content-Length-framed JSON-RPC 2.0 client over a pair of pipes (matches StreamJsonRpc's default framing).
actor JSONRPCConnection {
    private let input: FileHandle   // engine stdin  (we write)
    private let output: FileHandle  // engine stdout (we read)
    private var nextId = 1
    private var buffer = Data()

    init(input: FileHandle, output: FileHandle) {
        self.input = input
        self.output = output
    }

    func invoke<T: Decodable>(_ method: String, params: [Any] = [], as type: T.Type) async throws -> T {
        let id = nextId; nextId += 1
        var msg: [String: Any] = ["jsonrpc": "2.0", "id": id, "method": method]
        if !params.isEmpty { msg["params"] = params }
        let body = try JSONSerialization.data(withJSONObject: msg)
        let header = "Content-Length: \(body.count)\r\n\r\n".data(using: .utf8)!
        try input.write(contentsOf: header)
        try input.write(contentsOf: body)

        let response = try readMessage()
        if let error = response["error"] as? [String: Any] {
            throw NSError(domain: "engine", code: (error["code"] as? Int) ?? -1,
                          userInfo: [NSLocalizedDescriptionKey: (error["message"] as? String) ?? "rpc error"])
        }
        let resultObj = response["result"] ?? NSNull()
        // `.fragmentsAllowed`: health/ping's result is the scalar "ok"; without it
        // JSONSerialization raises an uncatchable NSInvalidArgumentException on
        // top-level non-array/dictionary values. Dictionary results are unaffected.
        let data = try JSONSerialization.data(withJSONObject: resultObj, options: [.fragmentsAllowed])
        return try JSONDecoder().decode(T.self, from: data)
    }

    private func readMessage() throws -> [String: Any] {
        while true {
            if let msg = try takeFramed() { return msg }
            let chunk = output.availableData
            if chunk.isEmpty { throw NSError(domain: "engine", code: -2,
                userInfo: [NSLocalizedDescriptionKey: "engine closed the connection"]) }
            buffer.append(chunk)
        }
    }

    private func takeFramed() throws -> [String: Any]? {
        guard let headerEnd = buffer.range(of: Data("\r\n\r\n".utf8)) else { return nil }
        let header = String(data: buffer.subdata(in: 0..<headerEnd.lowerBound), encoding: .utf8) ?? ""
        guard let lenLine = header.split(separator: "\r\n").first(where: { $0.hasPrefix("Content-Length:") }),
              let len = Int(lenLine.dropFirst("Content-Length:".count).trimmingCharacters(in: .whitespaces))
        else { throw NSError(domain: "engine", code: -3,
              userInfo: [NSLocalizedDescriptionKey: "malformed frame header"]) }
        let bodyStart = headerEnd.upperBound
        guard buffer.count - bodyStart >= len else { return nil }
        let body = buffer.subdata(in: bodyStart..<(bodyStart + len))
        buffer.removeSubrange(0..<(bodyStart + len))
        return try JSONSerialization.jsonObject(with: body) as? [String: Any] ?? [:]
    }
}
