using System.Reflection;
using System.Text;

namespace DumpToolbox.Core;

public enum EofSlackApplyMode
{
    Direct,
    HashTrial
}

public sealed record EofSlackRule(
    string Section,
    string Name,
    string ApplicationContains,
    string DataPreparerContains,
    string SystemIdMatch,
    long DeltaSectors,
    string Confidence,
    EofSlackApplyMode ApplyMode = EofSlackApplyMode.Direct,
    int BufferSectorCount = 0,
    int BufferSectorOffsetStep = 0,
    int TailBlockSize = 2048,
    long MinimumFileLengthBytes = 0,
    bool RequireSameFileSource = false);

public sealed record EofSlackRuleSet(
    string FilePath,
    bool Enabled,
    IReadOnlyList<EofSlackRule> Rules,
    IReadOnlyList<string> Warnings);
public sealed record EofSlackAmbiguityRequest(
    string SystemId,
    string ApplicationId,
    string DataPreparerId,
    IReadOnlyList<EofSlackRule> MatchingRules,
    bool CanTryAllAndVerify);

public sealed record EofSlackAmbiguityDecision(
    string? RuleSection = null,
    bool TryAllAndVerify = false);


/// <summary>
/// Runtime-configurable mastering EOF-slack rules loaded from EOFSlackRules.ini.
/// Version-specific selection remains external; strong-hash recovery can also
/// project enabled Easy CD Creator observations into bounded family candidates.
/// </summary>
public static class EofSlackRuleService
{
    public const string ExternalFileName = "EOFSlackRules.ini";
    private const string EmbeddedDefaultName = "DumpToolbox.Core.EOFSlackRules.default.ini";

    public static string ExternalFilePath => Path.Combine(AppContext.BaseDirectory, ExternalFileName);

    public static bool EnsureDefaultFileBesideExecutable(out string? error)
    {
        error = null;
        string path = ExternalFilePath;
        if (File.Exists(path))
            return true;

        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            Assembly assembly = typeof(EofSlackRuleService).Assembly;
            using Stream? stream = assembly.GetManifestResourceStream(EmbeddedDefaultName);
            if (stream is null)
                throw new InvalidOperationException($"Embedded EOF slack rule template '{EmbeddedDefaultName}' was not found.");

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string text = reader.ReadToEnd();
            File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error = $"Could not create '{path}': {ex.Message}";
            return false;
        }
    }

    public static EofSlackRuleSet Load()
    {
        var warnings = new List<string>();
        if (!EnsureDefaultFileBesideExecutable(out string? createError))
        {
            if (!string.IsNullOrWhiteSpace(createError))
                warnings.Add(createError);
            return new EofSlackRuleSet(ExternalFilePath, false, Array.Empty<EofSlackRule>(), warnings);
        }

        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        string currentSection = "General";
        try
        {
            foreach (string raw in File.ReadLines(ExternalFilePath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                    continue;

                if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
                {
                    currentSection = line[1..^1].Trim();
                    if (!sections.ContainsKey(currentSection))
                        sections[currentSection] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    continue;
                }

                int equals = line.IndexOf('=');
                if (equals <= 0)
                    continue;

                string key = line[..equals].Trim();
                string value = line[(equals + 1)..].Trim();
                if (!sections.TryGetValue(currentSection, out Dictionary<string, string>? values))
                {
                    values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    sections[currentSection] = values;
                }
                values[key] = value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"Could not read '{ExternalFilePath}': {ex.Message}");
            return new EofSlackRuleSet(ExternalFilePath, false, Array.Empty<EofSlackRule>(), warnings);
        }

        AddVersionedDefaultRules(sections);
        bool globallyEnabled = GetBool(sections, "EOF-SlackData-Fix", "Enabled", true);
        var rules = new List<EofSlackRule>();
        foreach ((string sectionName, Dictionary<string, string> values) in sections
                     .Where(pair => pair.Key.StartsWith("Rule", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(pair => ParseRuleNumber(pair.Key))
                     .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!GetBool(values, "Enabled", true))
                continue;

            string app = Get(values, "ApplicationContains");
            string dataPreparer = Get(values, "DataPreparerContains");
            string system = Get(values, "SystemIdMatch", "*");
            string name = Get(values, "Name", sectionName);
            string confidence = Get(values, "Confidence");
            string applyModeText = Get(values, "ApplyMode", "Direct");

            if (string.IsNullOrWhiteSpace(app) && string.IsNullOrWhiteSpace(dataPreparer))
            {
                warnings.Add($"[{sectionName}] ignored: both ApplicationContains and DataPreparerContains are empty.");
                continue;
            }

            if (!long.TryParse(Get(values, "DeltaSectors"), out long delta) || delta <= 0)
            {
                warnings.Add($"[{sectionName}] ignored: DeltaSectors must be > 0.");
                continue;
            }

            if (!Enum.TryParse(applyModeText, ignoreCase: true, out EofSlackApplyMode applyMode) ||
                !Enum.IsDefined(applyMode))
            {
                warnings.Add($"[{sectionName}] ignored: ApplyMode must be Direct or HashTrial.");
                continue;
            }

            // RequireExpectedHash was briefly documented while this safety control was
            // being prototyped. Continue to accept it as a backwards-compatible alias.
            if (GetBool(values, "RequireExpectedHash", false))
                applyMode = EofSlackApplyMode.HashTrial;

            if (!int.TryParse(Get(values, "BufferSectorCount", "0"), out int bufferCount) || bufferCount < 0 || bufferCount > 512 ||
                !int.TryParse(Get(values, "BufferSectorOffsetStep", "0"), out int offsetStep) || offsetStep > 0 || offsetStep < -64 ||
                (offsetStep != 0 && (bufferCount == 0 || applyMode != EofSlackApplyMode.HashTrial)))
            {
                warnings.Add($"[{sectionName}] ignored: buffered offsets require a bounded sector count, non-positive offset step and HashTrial mode.");
                continue;
            }
            if (!int.TryParse(Get(values, "TailBlockSize", "2048"), out int tailBlockSize) || tailBlockSize is not (512 or 1024 or 2048) ||
                !long.TryParse(Get(values, "MinimumFileLengthBytes", "0"), out long minimumFileLength) || minimumFileLength < 0 ||
                ((tailBlockSize != 2048 || minimumFileLength > 0 || GetBool(values, "RequireSameFileSource", false)) && applyMode != EofSlackApplyMode.HashTrial))
            {
                warnings.Add($"[{sectionName}] ignored: bounded file-tail rules require 512/1024/2048-byte blocks, a nonnegative minimum file length and HashTrial mode.");
                continue;
            }
            rules.Add(new EofSlackRule(sectionName, name, app, dataPreparer, system, delta, confidence, applyMode, bufferCount, offsetStep,
                tailBlockSize, minimumFileLength, GetBool(values, "RequireSameFileSource", false)));
        }

        return new EofSlackRuleSet(ExternalFilePath, globallyEnabled, rules, warnings);
    }

    private static void AddVersionedDefaultRules(Dictionary<string, Dictionary<string, string>> sections)
    {
        // Older generated catalogs predate this candidate. Supply just the new
        // embedded section in memory; preserve the user's INI and any explicit
        // override (including Enabled=false). Unversioned/custom catalogs are
        // left alone, as are omissions in catalogs already at version 9.
        const string section = "RuleFoxBurner31";
        if (sections.ContainsKey(section) ||
            !sections.TryGetValue("EOF-SlackData-Fix", out var general) ||
            !int.TryParse(Get(general, "FormatVersion"), out int version) || version is < 1 or >= 9) return;

        using Stream? stream = typeof(EofSlackRuleService).Assembly.GetManifestResourceStream(EmbeddedDefaultName);
        if (stream is null) return;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool inside = false;
        while (reader.ReadLine() is string raw)
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (inside) break;
                inside = line.Equals("[" + section + "]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inside || line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
            int equals = line.IndexOf('=');
            if (equals > 0) values[line[..equals].Trim()] = line[(equals + 1)..].Trim();
        }
        if (values.Count > 0) sections.Add(section, values);
    }

    public static IReadOnlyList<EofSlackRule> FindMatches(
        EofSlackRuleSet ruleSet,
        string systemId,
        string applicationId,
        string dataPreparerId)
    {
        if (!ruleSet.Enabled)
            return Array.Empty<EofSlackRule>();

        // A family fallback can repeat a version-specific recipe. Test it once,
        // retaining the stronger verification requirement when either requests it.
        return ruleSet.Rules
            .Where(rule => Matches(rule, systemId, applicationId, dataPreparerId))
            .GroupBy(rule => (rule.DeltaSectors, rule.BufferSectorCount, rule.BufferSectorOffsetStep,
                rule.TailBlockSize, rule.MinimumFileLengthBytes, rule.RequireSameFileSource))
            .Select(group => group.Any(rule => rule.ApplyMode == EofSlackApplyMode.HashTrial)
                ? group.First() with { ApplyMode = EofSlackApplyMode.HashTrial }
                : group.First())
            .ToArray();
    }

    internal static IReadOnlyList<EofSlackRule> FindFamilyHashTrialFallbacks(EofSlackRuleSet ruleSet,
        string systemId, string applicationId, string dataPreparerId)
    {
        if (!ruleSet.Enabled || !applicationId.Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase) &&
            !dataPreparerId.Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase)) return [];
        var result = new List<EofSlackRule>();
        foreach (var rule in ruleSet.Rules.Where(r => r.ApplicationContains.Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => Matches(r, systemId, applicationId, dataPreparerId)))
        {
            var fallback = rule with { Section = "FamilyFallback-" + rule.Section,
                Name = "Easy CD Creator family trial: " + rule.Name, ApplyMode = EofSlackApplyMode.HashTrial };
            result.Add(fallback);
            // The 2592/27 cached-sector layout generalizes to the known 2688/28, 2976/31 and 3072/32 deltas. This
            // remains a hash-only trial.
            if (rule.BufferSectorCount == 0 && rule.DeltaSectors is >= 2592 and <= 49152 && rule.DeltaSectors % 96 == 0)
                result.Add(fallback with { Section = fallback.Section + "-Cached",
                    Name = $"Easy CD Creator cached-sector family trial: delta {rule.DeltaSectors}, period {rule.DeltaSectors / 96}, step -4",
                    BufferSectorCount = (int)(rule.DeltaSectors / 96), BufferSectorOffsetStep = -4 });
        }
        return result.DistinctBy(r => (r.DeltaSectors, r.BufferSectorCount, r.BufferSectorOffsetStep,
            r.TailBlockSize, r.MinimumFileLengthBytes, r.RequireSameFileSource)).ToArray();
    }

    private static bool Matches(EofSlackRule rule, string systemId, string applicationId, string dataPreparerId)
    {
        if (!string.IsNullOrWhiteSpace(rule.ApplicationContains) &&
            !applicationId.Contains(rule.ApplicationContains, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(rule.DataPreparerContains) &&
            !dataPreparerId.Contains(rule.DataPreparerContains, StringComparison.OrdinalIgnoreCase))
            return false;

        string actualSystem = systemId.Trim();
        string expectedSystem = rule.SystemIdMatch.Trim();
        if (expectedSystem == "*")
            return true;
        if (expectedSystem.Equals("<blank>", StringComparison.OrdinalIgnoreCase))
            return actualSystem.Length == 0;
        return actualSystem.Equals(expectedSystem, StringComparison.OrdinalIgnoreCase);
    }

    private static int ParseRuleNumber(string section)
    {
        string suffix = section.Length > 4 ? section[4..] : string.Empty;
        return int.TryParse(suffix, out int value) ? value : int.MaxValue;
    }

    private static string Get(
        IReadOnlyDictionary<string, Dictionary<string, string>> sections,
        string section,
        string key,
        string defaultValue = "")
        => sections.TryGetValue(section, out Dictionary<string, string>? values)
            ? Get(values, key, defaultValue)
            : defaultValue;

    private static string Get(IReadOnlyDictionary<string, string> values, string key, string defaultValue = "")
        => values.TryGetValue(key, out string? value) ? value : defaultValue;

    private static bool GetBool(
        IReadOnlyDictionary<string, Dictionary<string, string>> sections,
        string section,
        string key,
        bool defaultValue)
        => sections.TryGetValue(section, out Dictionary<string, string>? values)
            ? GetBool(values, key, defaultValue)
            : defaultValue;

    private static bool GetBool(IReadOnlyDictionary<string, string> values, string key, bool defaultValue)
    {
        string text = Get(values, key);
        if (text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1" || text.Equals("yes", StringComparison.OrdinalIgnoreCase))
            return true;
        if (text.Equals("false", StringComparison.OrdinalIgnoreCase) || text == "0" || text.Equals("no", StringComparison.OrdinalIgnoreCase))
            return false;
        return defaultValue;
    }
}
