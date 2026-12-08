namespace HaloPsaMcp.Modules.HaloPsa.Services;

/// <summary>Tool input this server refuses. The message is ours, so it is safe to show to MCP clients.</summary>
internal sealed class ToolInputException : ArgumentException {
    public ToolInputException() { }

    public ToolInputException(string message) : base(message) { }

    public ToolInputException(string message, Exception innerException) : base(message, innerException) { }
}
