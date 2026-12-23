using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace HaloPsaMcp.Tests.TestDoubles;

/// <summary>Plays the browser's part of a sign-in: keeps the cookie from the consent page and answers its form.</summary>
internal static partial class BrowserSignIn {
    public static string Cookie(HttpResponseMessage consent) =>
        Assert.Single(consent.Headers.GetValues("Set-Cookie")).Split(';')[0];

    public static async Task<string> RequestIdAsync(HttpResponseMessage consent) {
        Assert.Equal(HttpStatusCode.OK, consent.StatusCode);
        return RequestInput().Match(await consent.Content.ReadAsStringAsync()).Groups[1].Value;
    }

    public static async Task<HttpResponseMessage> AnswerAsync(
        HttpClient client, HttpResponseMessage consent, string decision = "continue", string? cookie = null) {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/authorize") {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["request"] = await RequestIdAsync(consent), ["decision"] = decision
            })
        };
        request.Headers.Add("Cookie", cookie ?? Cookie(consent));
        return await client.SendAsync(request);
    }

    public static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string cookie) {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    [GeneratedRegex("name=\"request\" value=\"([0-9a-f]+)\"")]
    private static partial Regex RequestInput();
}
