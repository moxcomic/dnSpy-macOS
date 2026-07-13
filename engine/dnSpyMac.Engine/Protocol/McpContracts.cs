namespace DnSpyMac.Engine.Protocol;

/// Result of mcp/start and mcp/status. Url = http://127.0.0.1:<bound-port>/mcp (authoritative even when port:0 was
/// requested); Token = the bearer token; Tools = the exposed catalog for the app panel; Error set only on failure.
public record McpStartResult(bool Ok, string? Url, string? Token, McpToolInfo[] Tools, string? Error);

/// One exposed MCP tool, for the app's catalog display.
public record McpToolInfo(string Name, string Description);
