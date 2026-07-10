import XCTest
@testable import dnSpy

final class JSONRPCConnectionTests: XCTestCase {
    private func writeFrame(_ obj: [String: Any], to fh: FileHandle) {
        let body = try! JSONSerialization.data(withJSONObject: obj)
        fh.write("Content-Length: \(body.count)\r\n\r\n".data(using: .utf8)!)
        fh.write(body)
    }

    // Read `count` Content-Length frames synchronously from a handle (the request side of the pipe).
    private func readFrames(_ count: Int, from fh: FileHandle) -> [[String: Any]] {
        var buf = Data(); var out: [[String: Any]] = []
        while out.count < count {
            buf.append(fh.availableData)
            while let r = buf.range(of: Data("\r\n\r\n".utf8)) {
                let header = String(data: buf.subdata(in: 0..<r.lowerBound), encoding: .utf8) ?? ""
                guard let line = header.split(separator: "\r\n").first(where: { $0.hasPrefix("Content-Length:") }),
                      let len = Int(line.dropFirst("Content-Length:".count).trimmingCharacters(in: .whitespaces)),
                      buf.count - r.upperBound >= len else { break }
                let body = buf.subdata(in: r.upperBound..<(r.upperBound + len))
                buf.removeSubrange(0..<(r.upperBound + len))
                out.append((try? JSONSerialization.jsonObject(with: body)) as? [String: Any] ?? [:])
            }
        }
        return out
    }

    func testCorrelatesResponsesById() async throws {
        let toEngine = Pipe(); let fromEngine = Pipe()
        let conn = JSONRPCConnection(input: toEngine.fileHandleForWriting, output: fromEngine.fileHandleForReading)

        async let a = conn.invoke("m1", params: [], as: String.self)
        async let b = conn.invoke("m2", params: [], as: String.self)
        // learn each request's id, then reply out of order — each id → its own method's result
        let reqs = readFrames(2, from: toEngine.fileHandleForReading)
        var idOf: [String: Int] = [:]
        for r in reqs { idOf[r["method"] as! String] = (r["id"] as! Int) }
        writeFrame(["jsonrpc": "2.0", "id": idOf["m2"]!, "result": "r2"], to: fromEngine.fileHandleForWriting)
        writeFrame(["jsonrpc": "2.0", "id": idOf["m1"]!, "result": "r1"], to: fromEngine.fileHandleForWriting)
        let (ra, rb) = try await (a, b)
        XCTAssertEqual(ra, "r1")   // m1's invoke resolved with m1's response despite out-of-order delivery
        XCTAssertEqual(rb, "r2")
    }

    func testDispatchesNotification() async throws {
        let toEngine = Pipe(); let fromEngine = Pipe()
        let conn = JSONRPCConnection(input: toEngine.fileHandleForWriting, output: fromEngine.fileHandleForReading)
        let got = expectation(description: "notification")
        await conn.register("debug/state") { msg in
            let p = (msg["params"] as? [Any])?.first as? [String: Any] ?? msg["params"] as? [String: Any]
            if (p?["state"] as? String) == "paused" { got.fulfill() }
        }
        writeFrame(["jsonrpc": "2.0", "method": "debug/state", "params": [["state": "paused", "threadId": 1]]],
                   to: fromEngine.fileHandleForWriting)
        await fulfillment(of: [got], timeout: 2)
    }
}
