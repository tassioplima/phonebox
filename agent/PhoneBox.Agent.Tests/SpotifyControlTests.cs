using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using PhoneBox.Agent;
using Xunit;

public sealed class SpotifyControlTests
{
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request);
    }
    private sealed class Fixture : IDisposable
    {
        public readonly string DirectoryPath = Path.Combine(Path.GetTempPath(), "phonebox-spotify-" + Guid.NewGuid().ToString("N"));
        public ConfigStore Config { get; }
        public Fixture(bool manual = false)
        {
            Directory.CreateDirectory(DirectoryPath);
            var path = Path.Combine(DirectoryPath,"config.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new { controls = new { spotifyClientId = "test-client", spotifyToken = manual ? "manual-token" : null } }));
            Config = new ConfigStore(path);
        }
        public SpotifyControl Create(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) => new(Config,new AgentEndpoint(19885),new HttpClient(new Handler(handler)));
        public void Dispose() => Directory.Delete(DirectoryPath, true);
    }
    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) {Content=new StringContent(json,Encoding.UTF8,"application/json")};

    [Fact]
    public void TracksCarryTheSmallestUsableCoverFromSpotifysImageServer()
    {
        var track = SpotifyControl.TrackOf(JsonNode.Parse("""
            {"uri":"spotify:track:0000000000000000000001","name":"Song","artists":[{"name":"A"},{"name":"B"}],
             "album":{"images":[{"url":"https://i.scdn.co/image/big640","width":640},{"url":"https://i.scdn.co/image/mid300","width":300},
                                {"url":"https://i.scdn.co/image/tiny32","width":32}]},"external_urls":{"spotify":"https://open.spotify.com/x"}}
            """))!;
        Assert.Equal("A, B", track["artist"]!.GetValue<string>());
        Assert.Equal("https://i.scdn.co/image/mid300", track["image"]!.GetValue<string>());
        Assert.Null(track["external_urls"]); // only id, name, artist and cover reach the phone
    }

    [Fact]
    public async Task ThePlayingEpisodeAndQueuedEpisodesAreAskedFor()
    {
        using var fixture = new Fixture(manual: true);
        var asked = new List<string>();
        using var spotify = fixture.Create(r =>
        {
            asked.Add(r.RequestUri!.PathAndQuery);
            return Task.FromResult(r.RequestUri!.AbsolutePath.EndsWith("/queue")
                ? Json("""{"queue":[]}""")
                : Json("""{"is_playing":true,"item":{"uri":"spotify:episode:0000000000000000000002","name":"Ep","show":{"name":"Show"},"images":[]}}"""));
        });
        var snap = await spotify.Snapshot(default);
        Assert.Equal("Ep", snap["current"]!["name"]!.GetValue<string>());
        Assert.All(asked.Where(path => !path.EndsWith("/devices")), path => Assert.Contains("additional_types=track,episode", path));
    }

    [Fact]
    public void CoversFromAnyOtherHostAreDropped()
    {
        var track = SpotifyControl.TrackOf(JsonNode.Parse("""
            {"uri":"spotify:track:0000000000000000000001","name":"Song","artists":[],
             "album":{"images":[{"url":"https://evil.example/i.scdn.co/image/x","width":300},{"url":"http://i.scdn.co/image/abc","width":300},
                                {"url":"https://i.scdn.co/image/abc?x=1","width":300}]}}
            """))!;
        Assert.Null(track["image"]);
    }

    [Fact]
    public void EpisodesUseTheShowNameAndTheirOwnImages()
    {
        var episode = SpotifyControl.TrackOf(JsonNode.Parse("""
            {"uri":"spotify:episode:0000000000000000000002","name":"Ep 1","show":{"name":"The Show"},
             "images":[{"url":"https://i.scdn.co/image/ep64","width":64}]}
            """))!;
        Assert.Equal("The Show", episode["artist"]!.GetValue<string>());
        Assert.Equal("https://i.scdn.co/image/ep64", episode["image"]!.GetValue<string>());
    }

    [Fact]
    public async Task PkceUsesSingleUseStateAndDoesNotWriteTokensIntoSettings()
    {
        using var fixture = new Fixture(); var calls = 0; string? tokenBody = null;
        using var spotify = fixture.Create(async r=> { calls++; Assert.Equal("accounts.spotify.com",r.RequestUri!.Host); tokenBody=await r.Content!.ReadAsStringAsync();return Json("""{"access_token":"secret-access","refresh_token":"secret-refresh","expires_in":3600}"""); });
        var query = QueryHelpers.ParseQuery(new Uri(spotify.Begin()).Query);
        Assert.Equal("S256",query["code_challenge_method"]); Assert.Equal(43,query["code_challenge"].ToString().Length);
        Assert.Equal("http://127.0.0.1:19885/api/controls/spotify/callback",query["redirect_uri"]);
        var state=query["state"].ToString();
        Assert.False(await spotify.Complete("wrong-state","code",default)); Assert.Equal(0,calls);
        Assert.True(await spotify.Complete(state,"code",default));
        Assert.Contains("code_verifier=",tokenBody); Assert.False(spotify.HasPendingState(state));
        Assert.False(await spotify.Complete(state,"code",default)); Assert.Equal(1,calls);
        Assert.DoesNotContain("secret-access",File.ReadAllText(fixture.Config.Path));
        Assert.DoesNotContain("secret-refresh",JsonSerializer.Serialize(fixture.Config.Get().ToPublic()));
    }

    [Fact]
    public async Task StartingAnotherSignInInvalidatesThePreviousState()
    {
        using var fixture=new Fixture();using var spotify=fixture.Create(_=>throw new Exception("No token exchange expected"));
        var first=QueryHelpers.ParseQuery(new Uri(spotify.Begin()).Query)["state"].ToString();
        var second=QueryHelpers.ParseQuery(new Uri(spotify.Begin()).Query)["state"].ToString();
        Assert.False(spotify.HasPendingState(first));Assert.True(spotify.HasPendingState(second));
        await spotify.Disconnect(default);Assert.False(spotify.HasPendingState(second));
    }

    [Fact]
    public async Task DisconnectPersistsAcrossRestartAndDisablesManualTokenFallback()
    {
        using var fixture=new Fixture(manual:true);var calls=0;
        Task<HttpResponseMessage> Handler(HttpRequestMessage r){calls++;return Task.FromResult(Json("{}"));}
        using(var spotify=fixture.Create(Handler))await spotify.Disconnect(default);
        using(var restarted=fixture.Create(Handler))Assert.False((await restarted.Snapshot(default))["connected"]!.GetValue<bool>());
        Assert.Equal(0,calls);
    }

    [Fact]
    public async Task QueueCommandsRejectUnobservedItemsAndSaveUsesCurrentItem()
    {
        using var fixture=new Fixture(manual:true);var paths=new List<string>();
        using var spotify=fixture.Create(r=>{
            paths.Add(r.Method+" "+r.RequestUri!.PathAndQuery);
            return Task.FromResult(r.Method==HttpMethod.Put?new HttpResponseMessage(HttpStatusCode.NoContent):Json(r.RequestUri.AbsolutePath.EndsWith("queue")
                ? """{"queue":[{"uri":"spotify:track:abcdefghijklmnopqrstuv","name":"Queued","artists":[]}]}"""
                : """{"item":{"uri":"spotify:track:1234567890123456789012","name":"Current","artists":[]},"is_playing":true}"""));
        });
        Assert.False((await spotify.Act("play-queued","spotify:track:0000000000000000000000",default)).Ok);
        Assert.DoesNotContain(paths,p=>p.StartsWith("PUT"));
        Assert.True((await spotify.Act("favorite",null,default)).Ok);
        Assert.Contains(paths,p=>p.StartsWith("PUT /v1/me/library?uris=spotify%3Atrack%3A1234567890123456789012"));
    }

    [Fact]
    public async Task RateLimitSuppressesRepeatedHttpRequests()
    {
        using var fixture=new Fixture(manual:true);var calls=0;
        using var spotify=fixture.Create(_=>{calls++;var r=Json("{}",HttpStatusCode.TooManyRequests);r.Headers.RetryAfter=new(TimeSpan.FromSeconds(30));return Task.FromResult(r);});
        Assert.False((await spotify.Snapshot(default))["connected"]!.GetValue<bool>());
        Assert.False((await spotify.Act("favorite",null,default)).Ok);
        Assert.Equal(1,calls);
    }

    [Theory]
    [InlineData("spotify:track:1234567890123456789012",true)]
    [InlineData("https://example.com/",false)]
    [InlineData("spotify:playlist:../../token",false)]
    public void PlaybackTargetsAreSpotifyUrisOnly(string uri,bool valid)=>Assert.Equal(valid,SpotifyControl.PlaybackUri(uri));

    [Fact]
    public async Task ClientChangesInvalidateSnapshotReconnectClearsRateLimitAndEmptyRefreshPreservesToken()
    {
        using var fixture = new Fixture(manual: true);
        var rateLimit = false;
        var tokenCalls = 0;
        using var spotify = fixture.Create(req =>
        {
            if (req.RequestUri!.Host == "accounts.spotify.com")
            {
                tokenCalls++;
                return Task.FromResult(tokenCalls == 1
                    ? Json("""{"access_token":"a1","refresh_token":"keep-refresh","expires_in":30}""")
                    : Json("""{"access_token":"a2","refresh_token":"","expires_in":30}"""));
            }
            if (rateLimit)
            {
                var r429 = Json("{}", HttpStatusCode.TooManyRequests);
                r429.Headers.RetryAfter = new(TimeSpan.FromSeconds(120));
                return Task.FromResult(r429);
            }
            return Task.FromResult(req.RequestUri.AbsolutePath.EndsWith("/queue")
                ? Json("""{"queue":[]}""")
                : Json("""{"is_playing":true,"item":{"uri":"spotify:track:1111111111111111111111","name":"Song","artists":[]}}"""));
        });

        Assert.True((await spotify.Snapshot(default))["connected"]!.GetValue<bool>());

        // Changing clientId invalidates cached snapshot immediately
        File.WriteAllText(fixture.Config.Path, JsonSerializer.Serialize(new { controls = new { spotifyClientId = "other-client" } }));
        File.SetLastWriteTimeUtc(fixture.Config.Path, DateTime.UtcNow.AddMinutes(1));
        Assert.False((await spotify.Snapshot(default))["connected"]!.GetValue<bool>());

        // Rate limit lockout is cleared on PKCE Complete, and empty refresh_token="" preserves keep-refresh across refreshes
        File.WriteAllText(fixture.Config.Path, JsonSerializer.Serialize(new { controls = new { spotifyClientId = "pkce-client", spotifyToken = "temp-tok" } }));
        File.SetLastWriteTimeUtc(fixture.Config.Path, DateTime.UtcNow.AddMinutes(2));
        rateLimit = true;
        Assert.False((await spotify.Snapshot(default))["connected"]!.GetValue<bool>());
        rateLimit = false;
        await spotify.Disconnect(default);
        File.WriteAllText(fixture.Config.Path, JsonSerializer.Serialize(new { controls = new { spotifyClientId = "pkce-client" } }));
        File.SetLastWriteTimeUtc(fixture.Config.Path, DateTime.UtcNow.AddMinutes(3));
        var state = QueryHelpers.ParseQuery(new Uri(spotify.Begin()).Query)["state"].ToString();
        Assert.True(await spotify.Complete(state, "code", default));
        Assert.True((await spotify.Snapshot(default))["connected"]!.GetValue<bool>());
        Assert.Equal(4, tokenCalls); // 1 Complete + 3 refreshes (a short-lived token is renewed before each of the 3 reads; the later ones keep "keep-refresh")
    }

    [Fact]
    public void DevicesCarryOnlyWhatThePickerNeeds()
    {
        var list = SpotifyControl.DevicesOf(JsonNode.Parse("""
            {"devices":[{"id":"abc","name":"Pixel","type":"Smartphone","is_active":true,"volume_percent":40,"is_restricted":false,"secret":"x"},
                        {"id":"locked","name":"TV","type":"TV","is_active":false,"is_restricted":true},{"name":"no id"}]}
            """)).ToList();
        var d = Assert.Single(list)!;
        Assert.Equal("abc", d["id"]!.GetValue<string>());
        Assert.True(d["active"]!.GetValue<bool>());
        Assert.Null(d["secret"]);
    }

    [Fact]
    public async Task TransferMovesPlaybackOnlyToADeviceSpotifyListed()
    {
        using var fixture = new Fixture(manual: true);
        var calls = new List<string>();
        using var spotify = fixture.Create(async r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            calls.Add(r.Method + " " + path + (r.Content is null ? "" : " " + await r.Content.ReadAsStringAsync()));
            return path.EndsWith("/devices") ? Json("""{"devices":[{"id":"pixel1","name":"Pixel","type":"Smartphone","is_active":false}]}""")
                : path.EndsWith("/queue") ? Json("""{"queue":[]}""")
                : path.EndsWith("/currently-playing") || r.Method == HttpMethod.Get ? Json("{}") : new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        Assert.False((await spotify.Act("transfer", "guessed-id", default)).Ok);
        Assert.DoesNotContain(calls, c => c.StartsWith("PUT"));
        Assert.True((await spotify.Act("transfer", "pixel1", default)).Ok);
        Assert.Contains(calls, c => c.StartsWith("PUT /v1/me/player ") && c.Contains("\"device_ids\":[\"pixel1\"]") && c.Contains("\"play\":true"));
    }

    [Fact]
    public async Task VolumeAndSeekAreCheckedBeforeTheyReachSpotify()
    {
        using var fixture = new Fixture(manual: true);
        var calls = new List<string>();
        using var spotify = fixture.Create(r => { calls.Add(r.Method + " " + r.RequestUri!.PathAndQuery); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)); });
        Assert.False((await spotify.Act("volume", "150", default)).Ok);
        Assert.False((await spotify.Act("volume", "abc", default)).Ok);
        Assert.False((await spotify.Act("seek", "-5", default)).Ok);
        Assert.Empty(calls);
        Assert.True((await spotify.Act("volume", "40", default)).Ok);
        Assert.True((await spotify.Act("seek", "30000", default)).Ok);
        Assert.Contains("PUT /v1/me/player/volume?volume_percent=40", calls);
        Assert.Contains("PUT /v1/me/player/seek?position_ms=30000", calls);
        calls.Clear();
        Assert.True((await spotify.Act("stop", null, default)).Ok);
        Assert.Equal(["PUT /v1/me/player/pause", "PUT /v1/me/player/seek?position_ms=0"], calls);
    }

    [Fact]
    public async Task LibraryListsPlaylistsAndOnlyPlaysOnesItListed()
    {
        using var fixture = new Fixture(manual: true);
        var calls = new List<string>();
        using var spotify = fixture.Create(async r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            calls.Add(r.Method + " " + path + (r.Content is null ? "" : " " + await r.Content.ReadAsStringAsync()));
            return path.EndsWith("/playlists") ? Json("""{"items":[{"uri":"spotify:playlist:0000000000000000000001","name":"Gym","images":[{"url":"https://i.scdn.co/image/abc","width":300}],"tracks":{"total":42},"owner":"x"},{"uri":"spotify:show:0000000000000000000009","name":"Podcast"}]}""")
                : path.EndsWith("/tracks") ? Json("""{"items":[{"track":{"uri":"spotify:track:1111111111111111111111"}},{"track":null}]}""")
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var lib = await spotify.Library(default);
        var p = Assert.Single(lib["playlists"]!.AsArray())!;
        Assert.Equal("Gym", p["name"]!.GetValue<string>());
        Assert.Equal(42, p["tracks"]!.GetValue<int>());
        Assert.Null(p["owner"]);
        Assert.False((await spotify.Act("play-library", "spotify:playlist:9999999999999999999999", default)).Ok);
        Assert.DoesNotContain(calls, c => c.StartsWith("PUT"));
        Assert.True((await spotify.Act("play-library", "spotify:playlist:0000000000000000000001", default)).Ok);
        Assert.Contains(calls, c => c.StartsWith("PUT /v1/me/player/play") && c.Contains("context_uri"));
        Assert.True((await spotify.Act("play-library", "liked", default)).Ok);
        Assert.Contains(calls, c => c.StartsWith("PUT /v1/me/player/play") && c.Contains("spotify:track:1111111111111111111111"));
    }
}
