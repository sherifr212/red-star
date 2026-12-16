namespace RedStar.Base;

/// <summary>
/// Resolves a provider's API key from its configured value or, when that is blank, from an environment variable
/// the provider's options name (e.g. <see cref="IBMBobAgentOptions.ApiKeyEnvironmentVariable"/>,
/// <see cref="KiloAgentOptions.ApiKeyEnvironmentVariable"/>), so a key never has to sit in a config file.
/// </summary>
/// <remarks>
/// The variable is read when an agent or models client is built, not at configuration binding, so a test can pass
/// its own lookup and never touch the real machine's variables. The value is only ever placed on a request header;
/// never log or print it.
/// </remarks>
public static class ApiKeyEnvironment
{
    /// <summary>
    /// <paramref name="configuredKey"/> when set, otherwise the value of the variable named by
    /// <paramref name="variableName"/>; both trimmed. Null when neither holds one, or the name is blank.
    /// </summary>
    /// <param name="getEnvironmentVariable">Lookup override for tests; defaults to the process environment.</param>
    public static string? Resolve(string? configuredKey, string? variableName, Func<string, string?>? getEnvironmentVariable = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            return configuredKey.Trim();
        }

        if (string.IsNullOrWhiteSpace(variableName))
        {
            return null;
        }

        var fromEnvironment = (getEnvironmentVariable ?? Environment.GetEnvironmentVariable)(variableName.Trim());
        return string.IsNullOrWhiteSpace(fromEnvironment) ? null : fromEnvironment.Trim();
    }
}
