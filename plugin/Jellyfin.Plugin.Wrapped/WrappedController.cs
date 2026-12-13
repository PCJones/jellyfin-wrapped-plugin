using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Wrapped.Calc;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;

namespace Jellyfin.Plugin.Wrapped;

/// <summary>
/// Serves the story under /wrapped/ and its data under /wrapped/api/ (same answers as the former container).
/// Page files are public, reviews are not: everybody gets their own, admins all, a story link exactly one.
/// </summary>
[ApiController]
[Route("wrapped")]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed partial class WrappedController(IApplicationPaths paths, IUserManager users, ILibraryManager library, IAuthorizationService authorization, IAuthorizationPolicyProvider policies) : ControllerBase
{
    private static readonly ConcurrentDictionary<string, string?> Posters = new();
    private static readonly SemaphoreSlim Searches = new(2);   // so many poster searches at the same time, whoever asks
    private static readonly FileExtensionContentTypeProvider Types = new();

    internal static void ForgetPosters() => Posters.Clear();

    private string Store => BuildTask.Store(paths);
    private bool IsAdmin => User.IsInRole("Administrator");

    /// <summary>Signed in user, empty for API keys.</summary>
    private string Me => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out Guid g) && g != Guid.Empty ? g.ToString("N", CultureInfo.InvariantCulture) : string.Empty;

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex UserId();

    [GeneratedRegex(@"^  (\w+): (.+)$", RegexOptions.Multiline)]
    private static partial Regex SlideName();

    // ---------- page ----------
    [HttpGet("")]
    [HttpGet("{**file}")]
    [AllowAnonymous]
    public ActionResult Page(string? file)
    {
        Headers();
        if (string.IsNullOrEmpty(file))
        {
            if (Request.Path.Value?.EndsWith('/') != true) return Redirect(Request.PathBase + Request.Path + "/" + Request.QueryString);
            file = "index.html";
        }
        Stream? s = typeof(Plugin).Assembly.GetManifestResourceStream("web/" + file);
        if (s is null) return NotFound();
        string type = file.EndsWith(".yaml", StringComparison.Ordinal) ? "text/yaml" : Types.TryGetContentType(file, out string? t) ? t : "application/octet-stream";
        Response.Headers.CacheControl = "no-cache";
        return File(s, type.StartsWith("text/", StringComparison.Ordinal) ? type + "; charset=utf-8" : type);
    }

    // ---------- data ----------
    [HttpGet("api/config")]
    [AllowAnonymous]
    public ActionResult Config()
    {
        JsonObject o = Read("meta") ?? [];
        o["sharing"] = Sharing; o["disabled_slides"] = new JsonArray(Plugin.Instance!.Configuration.DisabledSlides.Select(x => (JsonNode)x).ToArray());
        return Json(o);
    }

    /// <summary>When the stories were calculated, for the settings page.</summary>
    [HttpGet("api/status")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult Status() => Json(Read("meta") is { } m ? new JsonObject
    {
        ["updated"] = System.IO.File.GetLastWriteTimeUtc(FileOf("meta")).ToString("o", CultureInfo.InvariantCulture), ["year"] = m["year"]?.DeepClone(),
        ["users"] = Directory.EnumerateFiles(Store, "*.json").Count(f => UserId().IsMatch(Path.GetFileNameWithoutExtension(f))),
    } : []);

    /// <summary>Slides of this version with their names and the built-in genre lists, for the settings page.</summary>
    [HttpGet("api/slides")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult Slides()
    {
        using var r = new StreamReader(typeof(Plugin).Assembly.GetManifestResourceStream("web/slides/deck.yaml")!);
        string names = r.ReadToEnd().Split("\nnames:", 2)[1];
        return Json(new JsonObject { ["slides"] = new JsonArray(SlideName().Matches(names).Select(m => (JsonNode)new JsonObject { ["id"] = m.Groups[1].Value, ["name"] = m.Groups[2].Value.Trim() }).ToArray()),
            ["genres"] = string.Join(", ", Stats.GenreShown.Keys) + ". Merged: " + string.Join(", ", Stats.GenreAlias.Select(g => $"{g.Key} = {g.Value}")), ["ignored"] = string.Join(", ", Stats.DefaultIgnored) });
    }

    [HttpGet("api/me")]
    [Authorize]
    public ActionResult Mine()
    {
        string id = Me; var res = new JsonObject { ["user"] = new JsonObject { ["id"] = id, ["name"] = User.Identity?.Name ?? string.Empty, ["admin"] = IsAdmin }, ["stats"] = Review(id) };
        if (IsAdmin)
            res["users"] = new JsonArray(users.GetUsers().Select(u => (Id: u.Id.ToString("N", CultureInfo.InvariantCulture), u.Username)).Select(u => (u.Id, u.Username, Has: System.IO.File.Exists(FileOf(u.Id))))
                .OrderBy(u => !u.Has).ThenBy(u => u.Username.ToLowerInvariant(), StringComparer.Ordinal).Select(u => (JsonNode)new JsonObject { ["id"] = u.Id, ["name"] = u.Username, ["has_stats"] = u.Has }).ToArray());
        return Json(res);
    }

    [HttpGet("api/stats")]
    [Authorize]
    public ActionResult Other([FromQuery] string? user)
    {
        if (!UserId().IsMatch(user ?? string.Empty)) return Json(Error("bad_user"), 400);
        return user != Me && !IsAdmin ? Json(Error("forbidden"), 403) : Json(new JsonObject { ["stats"] = Review(user!) });
    }

    [HttpGet("api/sharelink")]
    [Authorize]
    public ActionResult ShareLink([FromQuery] string? user)
    {
        string id = string.IsNullOrEmpty(user) ? Me : user;
        if (!UserId().IsMatch(id) || (id != Me && !IsAdmin)) return Json(Error("forbidden"), 403);
        return Sharing == "off" ? Json(Error("sharing_disabled"), 403) : Json(new JsonObject { ["code"] = Code(id) });
    }

    [HttpGet("api/shared")]
    [AllowAnonymous]
    public async Task<ActionResult> Shared([FromQuery] string? c)
    {
        if (Sharing == "users" && !await SignedIn().ConfigureAwait(false)) return Json(Error("login_required"), 401);
        if (OwnerOf(c) is not { } id) return Json(Error("unknown_link"), 404);
        JsonObject? r = Review(id);
        return Json(new JsonObject { ["user"] = new JsonObject { ["id"] = id, ["name"] = r?["user"]?.GetValue<string>() ?? string.Empty, ["admin"] = false }, ["stats"] = r });
    }

    /// <summary>
    /// Current item with a picture for a title (a replaced file has a new id in Jellyfin). The answer is remembered.
    /// Only for titles of the review the caller may see (admins: any), so nobody can search the library with it.
    /// </summary>
    [HttpGet("api/poster")]
    [AllowAnonymous]
    public async Task<ActionResult> Poster([FromQuery] string? t, [FromQuery] string? c)
    {
        if ((c is null || Sharing == "users") && !await SignedIn().ConfigureAwait(false)) return Json(Error("no_token"), 401);
        string? owner = c is null ? Me : OwnerOf(c);
        if (owner is null) return Json(Error("unknown_link"), 404);
        string title = (t ?? string.Empty).Trim(); if (title.Length > 200) title = title[..200];
        string key = Py.Norm(title); if (key.Length == 0) return Json(Error("bad_request"), 400);
        if ((c is not null || !IsAdmin) && !Titles(Review(owner)).Any(x => Py.Norm(x) == key)) return Json(new JsonObject { ["id"] = null });
        if (Posters.TryGetValue(key, out string? id)) return Json(new JsonObject { ["id"] = id });
        if (!await Searches.WaitAsync(TimeSpan.FromSeconds(5), HttpContext.RequestAborted).ConfigureAwait(false)) return Json(Error("busy"), 429);
        try { id = Search(title, key); } finally { Searches.Release(); }
        if (Posters.Count > 5000) Posters.Clear();
        Posters[key] = id;
        return Json(new JsonObject { ["id"] = id });
    }

    private string? Search(string title, string key) => library.GetItemList(new InternalItemsQuery { SearchTerm = title, IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series], Recursive = true, Limit = 20 })
            .FirstOrDefault(i => Py.Norm(i.Name) == key && i.HasImage(ImageType.Primary))?.Id.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Every "title" in a review.</summary>
    private static IEnumerable<string> Titles(JsonNode? n) => n switch
    {
        JsonObject o => o.SelectMany(p => p.Key == "title" && p.Value is JsonValue v && v.TryGetValue(out string? s) ? [s] : Titles(p.Value)),
        JsonArray a => a.SelectMany(Titles),
        _ => [],
    };

    /// <summary>Title of the banner on the home page, empty if this user does not get one.</summary>
    [HttpGet("api/tile")]
    [Authorize]
    public ActionResult Tile()
    {
        bool show = Plugin.Instance!.Configuration.Banner switch { "everyone" => true, "admins" => IsAdmin, _ => false };
        // name and year of the stored reviews, not of the settings: those may already be changed for the next run
        return Json(show && Read("meta") is { } m ? new JsonObject { ["title"] = $"🍿 Dein {m["server_name"]} Wrapped {m["year"]}" } : []);
    }

    // ---------- helpers ----------
    private static string Sharing => Plugin.Instance!.Configuration.Sharing is "anyone" or "users" ? Plugin.Instance.Configuration.Sharing : "off";

    /// <summary>Same rule as for every other request to Jellyfin (valid token, allowed time, remote access).</summary>
    private async Task<bool> SignedIn() => (await authorization.AuthorizeAsync(User, await policies.GetDefaultPolicyAsync().ConfigureAwait(false)).ConfigureAwait(false)).Succeeded;

    private void Headers()
    {
        Response.Headers.XContentTypeOptions = "nosniff"; Response.Headers["Referrer-Policy"] = "same-origin"; Response.Headers.XFrameOptions = "SAMEORIGIN";
    }

    private ContentResult Json(JsonObject o, int status = 200)
    {
        Headers(); Response.Headers.CacheControl = "no-store";
        return new ContentResult { Content = o.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), ContentType = "application/json; charset=utf-8", StatusCode = status };
    }

    private static JsonObject Error(string code) => new() { ["error"] = code };
    private string FileOf(string name) => Path.Combine(Store, name + ".json");
    private JsonObject? Read(string name)
    {
        for (int i = 0; ; i++)
        {
            try { return JsonNode.Parse(System.IO.File.ReadAllText(FileOf(name))) as JsonObject; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { if (i == 2) return null; Thread.Sleep(20); }   // may just be exchanged
        }
    }

    private JsonObject? Review(string id) => UserId().IsMatch(id) ? Read(id) : null;

    // Story links: code = HMAC(secret, user id), nothing is stored
    private static byte[] Secret => Encoding.UTF8.GetBytes(Plugin.Instance!.Configuration.ShareSecret);
    private static string Code(string id) => Convert.ToBase64String(HMACSHA256.HashData(Secret, Encoding.UTF8.GetBytes(id))).Replace('+', '-').Replace('/', '_')[..22];

    private string? OwnerOf(string? code)
    {
        if (Sharing == "off" || Secret.Length == 0 || code is not { Length: 22 } || !Directory.Exists(Store)) return null;
        byte[] given = Encoding.UTF8.GetBytes(code);
        return Directory.EnumerateFiles(Store, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!).FirstOrDefault(id => UserId().IsMatch(id) && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Code(id)), given));
    }
}
