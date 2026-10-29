using System.Net;
using System.Text.Json.Serialization;

namespace PostFree.Core.Assistant;

/// <summary>The wire protocol. Ollama, LM Studio, OpenRouter, Groq, Azure-style gateways and other compatible servers all use
/// <see cref="OpenAICompatible"/> with their own base URL.</summary>
public enum AssistantProvider { OpenAICompatible, Anthropic }

public enum AssistantRole { User, Assistant }

public sealed record AssistantMessage(AssistantRole Role, string Content);

/// <summary>A system prompt plus the conversation to send, as built by <see cref="AssistantPrompts"/>.</summary>
public sealed record AssistantPrompt(string System, IReadOnlyList<AssistantMessage> Messages);

/// <summary>A ready-made provider setup for the settings picker. <see cref="ModelHint"/> is a suggested model id, or null when
/// the user should pick one from <see cref="AssistantClient.ListModelsAsync"/>.</summary>
public sealed record AssistantPreset(string Name, AssistantProvider Provider, string BaseUrl, string? ModelHint);

/// <summary>
/// The optional assistant's provider setup. The assistant is off until the user configures it: nothing is sent anywhere before.
/// The API key is deliberately not part of this record (so serializing the settings can never write it): the app stores it
/// with <c>SecretProtector</c> and passes it to <see cref="AssistantClient"/> per call.
/// </summary>
public sealed record AssistantSettings
{
    public const string OpenAIBaseUrl = "https://api.openai.com/v1";
    public const string AnthropicBaseUrl = "https://api.anthropic.com/v1";
    public const string OllamaBaseUrl = "http://localhost:11434/v1";
    public const string LMStudioBaseUrl = "http://localhost:1234/v1";
    public const string OpenRouterBaseUrl = "https://openrouter.ai/api/v1";
    public const string AnthropicModel = "claude-sonnet-5-5";

    public AssistantProvider Provider { get; init; }
    /// <summary>Empty: the provider's default (<see cref="OpenAIBaseUrl"/> or <see cref="AnthropicBaseUrl"/>).</summary>
    public string BaseUrl { get; init; } = "";
    /// <summary>Empty: <see cref="AnthropicModel"/> for Anthropic; OpenAI-compatible providers need one set.</summary>
    public string Model { get; init; } = "";
    /// <summary>Null: the provider's default (some reasoning models accept no other).</summary>
    public double? Temperature { get; init; }
    public int MaxTokens { get; init; } = 4096;
    /// <summary>Longest wait for the reply to start and between streamed chunks; 0 = no limit.</summary>
    public int TimeoutSeconds { get; init; } = 120;

    [JsonIgnore]
    public string EffectiveBaseUrl =>
        (BaseUrl.Trim() is { Length: > 0 } url ? url : Provider == AssistantProvider.Anthropic ? AnthropicBaseUrl : OpenAIBaseUrl).TrimEnd('/');

    [JsonIgnore]
    public string EffectiveModel => Model.Trim() is { Length: > 0 } model ? model : Provider == AssistantProvider.Anthropic ? AnthropicModel : "";

    public static IReadOnlyList<AssistantPreset> Presets { get; } =
    [
        new("OpenAI", AssistantProvider.OpenAICompatible, OpenAIBaseUrl, null),
        new("Anthropic", AssistantProvider.Anthropic, AnthropicBaseUrl, AnthropicModel),
        new("Ollama (local)", AssistantProvider.OpenAICompatible, OllamaBaseUrl, "llama3.2"),
        new("LM Studio (local)", AssistantProvider.OpenAICompatible, LMStudioBaseUrl, null),
        new("OpenRouter", AssistantProvider.OpenAICompatible, OpenRouterBaseUrl, null),
    ];

    public static AssistantSettings From(AssistantPreset preset) =>
        new() { Provider = preset.Provider, BaseUrl = preset.BaseUrl, Model = preset.ModelHint ?? "" };
}

/// <summary>A failed assistant call, with a message fit to show the user. <see cref="Status"/> is the HTTP status, when there was one.</summary>
public sealed class AssistantException(string message, HttpStatusCode? status = null, Exception? inner = null) : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;
}
