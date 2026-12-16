namespace RedStar.Forge.Policy;

/// <summary>What a tool can do to the world. The permission mode decides per risk.</summary>
internal enum ToolRisk
{
    /// <summary>Reads the workspace; no side effects.</summary>
    Read,

    /// <summary>Creates or changes files inside the workspace.</summary>
    Write,

    /// <summary>Runs arbitrary processes: can do anything the user can, inside or outside the workspace.</summary>
    Execute,
}

/// <summary>How much the operator lets the model do without asking.</summary>
internal enum PermissionMode
{
    /// <summary>Reads only; writes and commands are refused.</summary>
    ReadOnly,

    /// <summary>Reads run; every write and command asks first. The default.</summary>
    Ask,

    /// <summary>Reads and writes run; commands ask first.</summary>
    AcceptEdits,

    /// <summary>Everything runs without asking. Only for trusted or sandboxed workspaces.</summary>
    Auto,
}

internal enum PermissionDecision
{
    Allow,
    Ask,
    Deny,
}

/// <summary>The mode x risk table. Kept as one explicit switch so the whole policy reads at a glance.</summary>
internal static class PermissionPolicy
{
    public static PermissionDecision Decide(PermissionMode mode, ToolRisk risk) => (mode, risk) switch
    {
        (_, ToolRisk.Read) => PermissionDecision.Allow,
        (PermissionMode.ReadOnly, _) => PermissionDecision.Deny,
        (PermissionMode.Ask, _) => PermissionDecision.Ask,
        (PermissionMode.AcceptEdits, ToolRisk.Write) => PermissionDecision.Allow,
        (PermissionMode.AcceptEdits, _) => PermissionDecision.Ask,
        (PermissionMode.Auto, _) => PermissionDecision.Allow,
        _ => PermissionDecision.Deny,
    };

    /// <summary>Parses a mode name case-insensitively (also accepts <c>read-only</c> / <c>accept-edits</c>).</summary>
    public static bool TryParseMode(string? value, out PermissionMode mode)
    {
        var normalized = (value ?? "").Trim().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal);
        return Enum.TryParse(normalized, ignoreCase: true, out mode) && Enum.IsDefined(mode) && !int.TryParse(normalized, out _);
    }
}