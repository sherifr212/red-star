namespace RedStar.Forge.Policy;

/// <summary>A tool call waiting for the operator's decision.</summary>
internal sealed record ApprovalRequest(string ToolName, ToolRisk Risk, string Summary);

/// <summary>The operator's answer.</summary>
internal enum ApprovalAnswer
{
    Deny,
    Allow,

    /// <summary>Allow, and don't ask again for this tool for the rest of the session.</summary>
    AllowToolForSession,
}

/// <summary>Asks the operator whether a gated tool call may run.</summary>
internal interface IApprovalGate
{
    Task<ApprovalAnswer> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken);
}

/// <summary>A gate with a fixed answer: headless runs (deny) and tests.</summary>
internal sealed class FixedApprovalGate(ApprovalAnswer answer) : IApprovalGate
{
    public static FixedApprovalGate DenyAll { get; } = new(ApprovalAnswer.Deny);

    public static FixedApprovalGate AllowAll { get; } = new(ApprovalAnswer.Allow);

    public List<ApprovalRequest> Requests { get; } = [];

    public Task<ApprovalAnswer> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(answer);
    }
}