using System.Security.Cryptography;
using Jellyfin.Plugin.Wrapped.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Wrapped;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths paths, IXmlSerializer xml) : base(paths, xml)
    {
        Instance = this;
        KeepBroken(xml);
        ConfigurationChanged += (_, _) => Protect();
        if (Configuration.ShareSecret.Length == 0)
        {
            Configuration.ShareSecret = NewSecret();
            SaveConfiguration();
        }

        Protect();
    }

    private static bool SameServer(string a, string b) => a.Trim() == b.Trim() || (Uri.TryCreate(a.Trim(), UriKind.Absolute, out Uri? x) && Uri.TryCreate(b.Trim(), UriKind.Absolute, out Uri? y)
        && Uri.Compare(x, y, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0);

    /// <summary>Jellyfin silently replaces an unreadable settings file with default values. Keep a copy, it contains the keys.</summary>
    private void KeepBroken(IXmlSerializer xml)
    {
        if (!File.Exists(ConfigurationFilePath)) return;
        try { xml.DeserializeFromFile(typeof(PluginConfiguration), ConfigurationFilePath); }
        catch (Exception)
        {
            try
            {
                string copy = ConfigurationFilePath + ".broken"; File.Copy(ConfigurationFilePath, copy, true);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                RestoredDefaults = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The settings file could not be read at start, a copy is next to it (.broken).</summary>
    internal static bool RestoredDefaults { get; private set; }

    private static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Secrets are never sent to the settings page, so an empty one means "unchanged".</summary>
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        if (configuration is PluginConfiguration c)
        {
            foreach (var p in typeof(PluginConfiguration).GetProperties().Where(p => p.CanWrite && p.PropertyType == typeof(string) && p.GetValue(c) is null)) p.SetValue(c, string.Empty);
            c.DisabledSlides = (c.DisabledSlides ?? []).Where(x => !string.IsNullOrEmpty(x)).Distinct().ToArray();
            // a stored key only goes to the server it was entered for
            if (string.IsNullOrWhiteSpace(c.TracearrApiKey) && SameServer(c.TracearrUrl, Configuration.TracearrUrl)) c.TracearrApiKey = Configuration.TracearrApiKey;
            if (string.IsNullOrWhiteSpace(c.SeerrApiKey) && SameServer(c.SeerrUrl, Configuration.SeerrUrl)) c.SeerrApiKey = Configuration.SeerrApiKey;
            c.ShareSecret = c.ShareSecret == "new" ? NewSecret() : Configuration.ShareSecret;
        }

        base.UpdateConfiguration(configuration);
    }

    /// <summary>The settings contain API keys: only the user of the server may read the file.</summary>
    private void Protect()
    {
        try { if (!OperatingSystem.IsWindows() && File.Exists(ConfigurationFilePath)) File.SetUnixFileMode(ConfigurationFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Wrapped";

    public override Guid Id => new("edf5c5d3-8261-4eb4-9836-c90db13ef7cf");

    public override string Description => "Yearly review for every user, as an animated story.";

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo { Name = Name, DisplayName = Name, EnableInMainMenu = true, EmbeddedResourcePath = "Jellyfin.Plugin.Wrapped.Configuration.configPage.html" },
    ];
}
