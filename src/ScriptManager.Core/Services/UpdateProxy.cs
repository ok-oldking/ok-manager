using System.Net;

namespace ScriptManager.Core.Services;

/// <summary>Only update clients and their helper processes opt into this proxy.</summary>
public sealed class UpdateProxy : IWebProxy
{
    public static UpdateProxy Shared { get; } = new();
    public const string DefaultAddress = "http://127.0.0.1:7897";
    private volatile Uri? _address;

    public static Uri? Parse(string? value)
    {
        var text = value?.Trim() ?? "";
        if (!text.Contains("://")) text = "http://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && uri.Port > 0
            && uri.UserInfo.Length == 0 && uri.PathAndQuery == "/" && uri.Fragment.Length == 0
            ? uri : null;
    }

    public void Configure(Uri? address) => _address = address;
    public ICredentials? Credentials { get; set; }
    public Uri? GetProxy(Uri destination) => _address ?? HttpClient.DefaultProxy.GetProxy(destination);
    public bool IsBypassed(Uri host) => _address is null && HttpClient.DefaultProxy.IsBypassed(host);
    public HttpClientHandler CreateHandler() => new() { Proxy = this };

    public Dictionary<string, string> EnvironmentForUpdate(Dictionary<string, string>? variables = null)
    {
        variables ??= new();
        if (_address is { } address)
        {
            variables["HTTP_PROXY"] = variables["HTTPS_PROXY"] = address.GetLeftPart(UriPartial.Authority);
            variables["NO_PROXY"] = "localhost,127.0.0.1,::1";
        }
        return variables;
    }
}
