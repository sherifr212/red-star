using System.ClientModel.Primitives;

namespace RedStar.Base.Agents.OpenRouter;

/// <summary>
/// OpenRouter app-attribution headers (<c>HTTP-Referer</c>, <c>X-OpenRouter-Title</c>,
/// <c>X-OpenRouter-Categories</c>) built from <see cref="OpenRouterAgentOptions"/>. These identify RedStar to
/// OpenRouter for analytics/rankings; they are not an authentication mechanism. A blank
/// <see cref="OpenRouterAgentOptions.AppUrl"/> yields no headers at all, since OpenRouter ignores the title
/// and categories without the referer.
/// </summary>
public static class OpenRouterAttribution
{
    public static IReadOnlyList<KeyValuePair<string, string>> GetHeaders(OpenRouterAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var headers = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrWhiteSpace(options.AppUrl))
        {
            return headers;
        }

        headers.Add(new("HTTP-Referer", options.AppUrl));
        if (!string.IsNullOrWhiteSpace(options.AppTitle))
        {
            headers.Add(new("X-OpenRouter-Title", options.AppTitle));
        }

        if (!string.IsNullOrWhiteSpace(options.AppCategories))
        {
            headers.Add(new("X-OpenRouter-Categories", options.AppCategories));
        }

        return headers;
    }

    /// <summary>Adds the headers to every request sent through an OpenAI SDK client pipeline.</summary>
    internal sealed class HeaderPolicy(IReadOnlyList<KeyValuePair<string, string>> headers) : PipelinePolicy
    {
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            Apply(message);
            ProcessNext(message, pipeline, currentIndex);
        }

        public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            Apply(message);
            await ProcessNextAsync(message, pipeline, currentIndex);
        }

        private void Apply(PipelineMessage message)
        {
            foreach (var (name, value) in headers)
            {
                message.Request.Headers.Set(name, value);
            }
        }
    }
}
