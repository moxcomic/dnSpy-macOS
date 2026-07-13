import XCTest
@testable import dnSpy

@MainActor
final class MCPTests: XCTestCase {
    func test_state_from_running() {
        let r = McpStartResult(ok: true, url: "http://127.0.0.1:5001/mcp", token: "tok",
                               tools: [McpToolInfo(name: "decompile", description: "d")], error: nil)
        guard case let .running(url, token, tools) = MCPStore.state(from: r) else { return XCTFail("expected running") }
        XCTAssertEqual(url, "http://127.0.0.1:5001/mcp")
        XCTAssertEqual(token, "tok")
        XCTAssertEqual(tools.count, 1)
    }

    func test_state_from_error_is_failed() {
        let r = McpStartResult(ok: false, url: nil, token: nil, tools: [], error: "bind failed")
        guard case let .failed(msg) = MCPStore.state(from: r) else { return XCTFail("expected failed") }
        XCTAssertEqual(msg, "bind failed")
    }

    func test_state_from_not_ok_no_error_is_stopped() {
        let r = McpStartResult(ok: false, url: nil, token: nil, tools: [], error: nil)
        XCTAssertEqual(MCPStore.state(from: r), .stopped)
    }

    func test_claude_command_embeds_url_and_token() {
        let cmd = MCPPanel.claudeCommand(url: "http://127.0.0.1:5001/mcp", token: "abc")
        XCTAssertEqual(cmd, "claude mcp add --transport http dnspy http://127.0.0.1:5001/mcp --header \"Authorization: Bearer abc\"")
    }

    func test_codex_config_has_url_and_bearer() {
        let cfg = MCPPanel.codexConfig(url: "http://127.0.0.1:5001/mcp", token: "abc")
        XCTAssertTrue(cfg.contains("url = \"http://127.0.0.1:5001/mcp\""))
        XCTAssertTrue(cfg.contains("Authorization = \"Bearer abc\""))
    }

    func test_usage_prompt_mentions_url_and_a_tool() {
        let p = MCPPanel.usagePrompt(url: "http://127.0.0.1:5001/mcp")
        XCTAssertTrue(p.contains("http://127.0.0.1:5001/mcp"))
        XCTAssertTrue(p.contains("decompile"))
    }
}
