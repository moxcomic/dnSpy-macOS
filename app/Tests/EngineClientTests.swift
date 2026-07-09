import XCTest
@testable import dnSpy

final class EngineClientTests: XCTestCase {
    @MainActor
    func testEngineConnects() async throws {
        let engine = EngineClient()
        await engine.start()
        guard case .connected = engine.state else {
            return XCTFail("engine did not connect: \(engine.state)")
        }
    }
}
