namespace RedStar.Base.Agents.LMStudio;

public static class LMStudioEndpoints
{
    /// <summary>
    /// LM Studio's native <c>/api/v1/*</c> endpoints hang off the server root (e.g.
    /// <c>http://127.0.0.1:1234/</c>), not the <c>/v1</c> OpenAI-compatible prefix
    /// <see cref="LMStudioAgentOptions.BaseUrl"/> is configured with -- strips a trailing <c>/v1</c> (with or
    /// without a trailing slash). Shared by <see cref="LMStudioModelsClient"/> and
    /// <see cref="LMStudioNativeChatClient"/>.
    /// </summary>
    public static string ServerRoot(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? trimmed[..^3] : trimmed;
    }

    public static Uri NativeChat(string baseUrl) => new(ServerRoot(baseUrl) + "/api/v1/chat");
}
