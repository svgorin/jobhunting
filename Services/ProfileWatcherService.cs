using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using JobHuntingAgent.Database;

namespace JobHuntingAgent.Services
{
    public sealed class ProfileLoadedEventArgs : EventArgs
    {
        public CandidateProfile Profile { get; init; } = new();
        public string FilePath { get; init; } = string.Empty;
        public string FileName => Path.GetFileName(FilePath);
        public string? Version { get; init; }
        public bool IsHotReload { get; init; }
        public DateTime LoadedAtUtc { get; init; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Discovers and loads the latest candidate profile JSON in the workspace folder on launch,
    /// and watches the folder for new or updated profile JSON files (with debouncing, retry on lock,
    /// and a lightweight periodic fallback poll for cloud-synced folders such as Google Drive).
    /// </summary>
    public sealed class ProfileWatcherService : IDisposable
    {
        private static readonly Regex VersionRegex = new(@"(?i)(?:^|[-_.])v(\d+)(?!\d)", RegexOptions.Compiled);
        private static readonly Regex CopySuffixRegex = new(@"\((\d+)\)\s*$", RegexOptions.Compiled);

        private readonly string _watchDirectory;
        private readonly JobApplicationDb _db;
        private readonly object _syncLock = new();
        private readonly TimeSpan _debounceDelay;
        private readonly TimeSpan _fallbackPollInterval;

        private FileSystemWatcher? _watcher;
        private Timer? _debounceTimer;
        private Timer? _pollTimer;
        private bool _isWatching;
        private bool _disposed;

        private CandidateProfile? _currentProfile;
        private string? _currentProfilePath;
        private string? _currentContentHash;
        private DateTime? _lastLoadedUtc;
        private string? _lastFailedProfilePath;
        private string? _lastFailedContentHash;

        public event EventHandler<ProfileLoadedEventArgs>? ProfileLoaded;

        public string WatchDirectory => _watchDirectory;

        public bool IsWatching
        {
            get
            {
                lock (_syncLock) return _isWatching;
            }
        }

        public CandidateProfile? CurrentProfile
        {
            get
            {
                lock (_syncLock) return _currentProfile;
            }
        }

        public string? CurrentProfilePath
        {
            get
            {
                lock (_syncLock) return _currentProfilePath;
            }
        }

        public DateTime? LastLoadedUtc
        {
            get
            {
                lock (_syncLock) return _lastLoadedUtc;
            }
        }

        public ProfileWatcherService(
            string watchDirectory,
            JobApplicationDb db,
            TimeSpan? debounceDelay = null,
            TimeSpan? fallbackPollInterval = null)
        {
            _watchDirectory = Path.GetFullPath(watchDirectory);
            _db = db;
            _debounceDelay = debounceDelay ?? TimeSpan.FromMilliseconds(450);
            _fallbackPollInterval = fallbackPollInterval ?? TimeSpan.FromSeconds(5);
        }

        /// <summary>
        /// Scans the watched folder and loads the latest profile JSON if available.
        /// Returns the loaded profile, or null if no valid profile JSON exists in the folder.
        /// </summary>
        public CandidateProfile? LoadLatestProfile(bool isHotReload = false, bool forceReload = false)
        {
            lock (_syncLock)
            {
                if (_disposed) return _currentProfile;

                string? latestFile = FindLatestProfileFile(_watchDirectory);
                if (string.IsNullOrWhiteSpace(latestFile))
                {
                    return _currentProfile;
                }

                string? rawJson = ReadFileWithRetry(latestFile);
                if (string.IsNullOrWhiteSpace(rawJson))
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"[Profile] Warning: Could not read profile file '{Path.GetFileName(latestFile)}' (empty or locked).");
                    Console.ResetColor();
                    return _currentProfile;
                }

                string contentHash = ComputeSha256(rawJson);
                bool sameFile = string.Equals(_currentProfilePath, latestFile, StringComparison.OrdinalIgnoreCase);
                if (!forceReload && sameFile && string.Equals(_currentContentHash, contentHash, StringComparison.Ordinal))
                {
                    return _currentProfile;
                }

                CandidateProfile? parsed = TryParseProfileJson(rawJson, latestFile);
                if (parsed == null)
                {
                    bool alreadyReported = string.Equals(_lastFailedProfilePath, latestFile, StringComparison.OrdinalIgnoreCase)
                                           && string.Equals(_lastFailedContentHash, contentHash, StringComparison.Ordinal);
                    if (!alreadyReported)
                    {
                        _lastFailedProfilePath = latestFile;
                        _lastFailedContentHash = contentHash;
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.WriteLine($"[Profile] Warning: '{Path.GetFileName(latestFile)}' is not a valid candidate profile JSON. Keeping previous profile.");
                        Console.ResetColor();
                    }
                    return _currentProfile;
                }

                _lastFailedProfilePath = null;
                _lastFailedContentHash = null;
                _currentProfile = parsed;
                _currentProfilePath = latestFile;
                _currentContentHash = contentHash;
                _lastLoadedUtc = DateTime.UtcNow;

                // Persist to SQLite so /api/status and cached lookups stay in sync
                try
                {
                    string serialized = JsonSerializer.Serialize(parsed, new JsonSerializerOptions { WriteIndented = true });
                    _db.SaveLearnedProfile(serialized, latestFile, parsed.CoverLetterTemplatePath);
                }
                catch (Exception ex)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"[Profile] Warning: Failed to persist loaded profile to SQLite: {ex.Message}");
                    Console.ResetColor();
                }

                var args = new ProfileLoadedEventArgs
                {
                    Profile = parsed,
                    FilePath = latestFile,
                    Version = parsed.ProfileVersion,
                    IsHotReload = isHotReload,
                    LoadedAtUtc = _lastLoadedUtc.Value
                };

                ProfileLoaded?.Invoke(this, args);
                return parsed;
            }
        }

        /// <summary>
        /// Starts watching the workspace folder for newly created, renamed, updated, or deleted profile JSON files.
        /// </summary>
        public void StartWatching()
        {
            lock (_syncLock)
            {
                if (_disposed || _isWatching) return;

                if (!Directory.Exists(_watchDirectory))
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"[Watcher] Cannot watch folder because it does not exist: {_watchDirectory}");
                    Console.ResetColor();
                    return;
                }

                _debounceTimer = new Timer(_ => OnDebouncedCheck(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _pollTimer = new Timer(_ => OnFallbackPoll(), null, _fallbackPollInterval, _fallbackPollInterval);

                InitializeFileSystemWatcher();
                _isWatching = true;
            }
        }

        public void StopWatching()
        {
            lock (_syncLock)
            {
                _isWatching = false;

                if (_watcher != null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Dispose();
                    _watcher = null;
                }

                _debounceTimer?.Dispose();
                _debounceTimer = null;

                _pollTimer?.Dispose();
                _pollTimer = null;
            }
        }

        private void InitializeFileSystemWatcher()
        {
            try
            {
                _watcher?.Dispose();
                _watcher = new FileSystemWatcher(_watchDirectory, "*.json")
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName
                                 | NotifyFilters.LastWrite
                                 | NotifyFilters.CreationTime
                                 | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024
                };

                _watcher.Created += OnFileSystemEvent;
                _watcher.Changed += OnFileSystemEvent;
                _watcher.Deleted += OnFileSystemEvent;
                _watcher.Renamed += OnFileRenamedEvent;
                _watcher.Error += OnWatcherError;
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[Watcher] FileSystemWatcher initialization warning ({ex.Message}). Continuing with periodic folder polling.");
                Console.ResetColor();
            }
        }

        private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
        {
            if (IsProfileJsonFileName(e.Name))
            {
                ScheduleDebouncedCheck();
            }
        }

        private void OnFileRenamedEvent(object sender, RenamedEventArgs e)
        {
            if (IsProfileJsonFileName(e.Name) || IsProfileJsonFileName(e.OldName))
            {
                ScheduleDebouncedCheck();
            }
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[Watcher] FileSystemWatcher error: {e.GetException()?.Message}. Re-initializing watcher...");
            Console.ResetColor();

            lock (_syncLock)
            {
                if (_disposed || !_isWatching) return;
                if (Directory.Exists(_watchDirectory))
                {
                    InitializeFileSystemWatcher();
                }
            }

            ScheduleDebouncedCheck();
        }

        private void ScheduleDebouncedCheck()
        {
            lock (_syncLock)
            {
                if (_disposed || !_isWatching || _debounceTimer == null) return;
                _debounceTimer.Change(_debounceDelay, Timeout.InfiniteTimeSpan);
            }
        }

        private void OnDebouncedCheck()
        {
            try
            {
                LoadLatestProfile(isHotReload: true);
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[Watcher] Error while reloading profile: {ex.Message}");
                Console.ResetColor();
            }
        }

        private void OnFallbackPoll()
        {
            try
            {
                if (_disposed || !Directory.Exists(_watchDirectory)) return;

                string? latestFile = FindLatestProfileFile(_watchDirectory);
                if (string.IsNullOrWhiteSpace(latestFile)) return;

                bool shouldCheck;
                lock (_syncLock)
                {
                    if (_disposed || !_isWatching) return;
                    if (!string.Equals(_currentProfilePath, latestFile, StringComparison.OrdinalIgnoreCase))
                    {
                        shouldCheck = true;
                    }
                    else
                    {
                        DateTime writeUtc = File.GetLastWriteTimeUtc(latestFile);
                        shouldCheck = !_lastLoadedUtc.HasValue || writeUtc > _lastLoadedUtc.Value;
                    }
                }

                if (shouldCheck)
                {
                    LoadLatestProfile(isHotReload: true);
                }
            }
            catch
            {
                // Transient IO errors during background polling are ignored until the next tick
            }
        }

        public static bool IsProfileJsonFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return false;

            string name = Path.GetFileName(fileName);
            if (name.StartsWith(".", StringComparison.Ordinal) || name.StartsWith("~$", StringComparison.Ordinal))
                return false;

            if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return false;

            return name.Contains("profile", StringComparison.OrdinalIgnoreCase);
        }

        public static string? FindLatestProfileFile(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return null;

            var candidates = new DirectoryInfo(directory)
                .EnumerateFiles("*.json", SearchOption.TopDirectoryOnly)
                .Where(f => !f.Attributes.HasFlag(FileAttributes.Hidden))
                .Where(f => IsProfileJsonFileName(f.Name))
                .Select(f =>
                {
                    var (version, hasExplicitVersion, copyNum) = ParseVersionFromFileName(f.Name);
                    return new ProfileFileCandidate
                    {
                        Info = f,
                        Version = version,
                        HasExplicitVersion = hasExplicitVersion,
                        CopyNumber = copyNum,
                        LastWriteUtc = f.LastWriteTimeUtc
                    };
                })
                .ToList();

            if (candidates.Count == 0)
                return null;

            // If any unversioned profile file is newer on disk than the highest versioned file,
            // inspect its JSON `file_version` field so unversioned filenames with a newer internal version still win.
            var maxVersionedWriteUtc = candidates
                .Where(c => c.HasExplicitVersion)
                .Select(c => (DateTime?)c.LastWriteUtc)
                .DefaultIfEmpty(null)
                .Max();

            foreach (var c in candidates.Where(c => !c.HasExplicitVersion))
            {
                if (!maxVersionedWriteUtc.HasValue || c.LastWriteUtc > maxVersionedWriteUtc.Value)
                {
                    int? embeddedVersion = TryPeekEmbeddedVersion(c.Info.FullName);
                    if (embeddedVersion.HasValue)
                    {
                        c.Version = embeddedVersion.Value;
                        c.HasExplicitVersion = true;
                    }
                }
            }

            var latest = candidates
                .OrderByDescending(c => c.Version)
                .ThenByDescending(c => c.CopyNumber)
                .ThenByDescending(c => c.LastWriteUtc)
                .ThenByDescending(c => c.Info.Name, StringComparer.OrdinalIgnoreCase)
                .First();

            return latest.Info.FullName;
        }

        public static (int Version, bool HasExplicitVersion, int CopyNumber) ParseVersionFromFileName(string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);

            int copyNumber = 0;
            var copyMatch = CopySuffixRegex.Match(stem);
            if (copyMatch.Success && int.TryParse(copyMatch.Groups[1].Value, out int parsedCopy))
            {
                copyNumber = parsedCopy;
            }

            var versionMatch = VersionRegex.Match(stem);
            if (versionMatch.Success && int.TryParse(versionMatch.Groups[1].Value, out int parsedVersion))
            {
                return (parsedVersion, true, copyNumber);
            }

            return (0, false, copyNumber);
        }

        private static int? TryPeekEmbeddedVersion(string filePath)
        {
            try
            {
                string? raw = ReadFileWithRetry(filePath, maxAttempts: 2);
                if (string.IsNullOrWhiteSpace(raw)) return null;

                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("file_version", out var fv) &&
                    fv.ValueKind == JsonValueKind.String)
                {
                    string? vStr = fv.GetString();
                    if (!string.IsNullOrWhiteSpace(vStr))
                    {
                        var m = Regex.Match(vStr, @"(\d+)");
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int v))
                            return v;
                    }
                }
            }
            catch
            {
                // Ignore transient/invalid JSON during peek
            }

            return null;
        }

        private static string? ReadFileWithRetry(string filePath, int maxAttempts = 6)
        {
            int[] delaysMs = { 100, 200, 300, 500, 750, 1000 };

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    string content = reader.ReadToEnd();
                    if (!string.IsNullOrWhiteSpace(content))
                        return content;
                }
                catch (IOException)
                {
                    // File is still being written or synced
                }
                catch (UnauthorizedAccessException)
                {
                    // Brief lock on Windows/cloud drive
                }

                if (attempt < maxAttempts - 1)
                {
                    Thread.Sleep(delaysMs[Math.Min(attempt, delaysMs.Length - 1)]);
                }
            }

            return null;
        }

        public static CandidateProfile? TryParseProfileJson(string rawJson, string filePath)
        {
            try
            {
                var docOptions = new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                };

                using var doc = JsonDocument.Parse(rawJson, docOptions);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return null;

                // Rich Single Source of Truth schema (sergey_gorin_profile-vN.json)
                if (root.TryGetProperty("identity", out _) ||
                    root.TryGetProperty("experience_bricks", out _) ||
                    root.TryGetProperty("verified_skills", out _))
                {
                    return ParseRichProfile(root, rawJson, filePath);
                }

                // Fallback: flat CandidateProfile schema
                var serializerOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var flat = JsonSerializer.Deserialize<CandidateProfile>(rawJson, serializerOptions);
                if (flat != null && (!string.IsNullOrWhiteSpace(flat.FullName) || flat.Experience.Count > 0))
                {
                    flat.SourceProfilePath = filePath;
                    flat.MasterCvPath = filePath;
                    flat.RawProfileJson = rawJson;
                    var (ver, hasVer, _) = ParseVersionFromFileName(Path.GetFileName(filePath));
                    if (string.IsNullOrWhiteSpace(flat.ProfileVersion) && hasVer)
                    {
                        flat.ProfileVersion = $"v{ver}";
                    }
                    return flat;
                }

                return null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static CandidateProfile ParseRichProfile(JsonElement root, string rawJson, string filePath)
        {
            var profile = new CandidateProfile
            {
                GitHub = string.Empty,
                CoreSkills = new List<string>(),
                Experience = new List<JobRoleExperience>(),
                Education = new List<EducationEntry>(),
                Languages = new List<string>(),
                ModularBricks = new List<string>(),
                MasterCvPath = filePath,
                SourceProfilePath = filePath,
                RawProfileJson = rawJson
            };

            profile.SchemaVersion = GetString(root, "schema_version");
            profile.ProfileVersion = GetString(root, "file_version");
            if (string.IsNullOrWhiteSpace(profile.ProfileVersion))
            {
                var (ver, hasVer, _) = ParseVersionFromFileName(Path.GetFileName(filePath));
                if (hasVer) profile.ProfileVersion = $"v{ver}";
            }

            // Identity
            if (root.TryGetProperty("identity", out var identity) && identity.ValueKind == JsonValueKind.Object)
            {
                profile.FullName = GetString(identity, "full_name") ?? profile.FullName;
                profile.Email = GetString(identity, "email") ?? profile.Email;
                profile.Phone = GetString(identity, "phone_formatted")
                             ?? GetString(identity, "phone")
                             ?? profile.Phone;
                profile.Location = GetString(identity, "location") ?? profile.Location;
                profile.LinkedIn = GetString(identity, "linkedin") ?? profile.LinkedIn;
                profile.GitHub = GetString(identity, "github_or_portfolio") ?? string.Empty;
            }

            // Languages (strictly exclude proficiency == "None")
            if (root.TryGetProperty("languages", out var languages) && languages.ValueKind == JsonValueKind.Array)
            {
                foreach (var lang in languages.EnumerateArray())
                {
                    if (lang.ValueKind == JsonValueKind.String)
                    {
                        string? s = lang.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) profile.Languages.Add(s);
                    }
                    else if (lang.ValueKind == JsonValueKind.Object)
                    {
                        string? name = GetString(lang, "language");
                        string? prof = GetString(lang, "proficiency");
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        if (string.Equals(prof, "None", StringComparison.OrdinalIgnoreCase)) continue;

                        profile.Languages.Add(string.IsNullOrWhiteSpace(prof) ? name : $"{name} ({prof})");
                    }
                }
            }

            // Education
            if (root.TryGetProperty("education", out var education) && education.ValueKind == JsonValueKind.Array)
            {
                foreach (var edu in education.EnumerateArray())
                {
                    if (edu.ValueKind != JsonValueKind.Object) continue;

                    string degree = GetString(edu, "degree") ?? GetString(edu, "course") ?? string.Empty;
                    string institution = GetString(edu, "institution") ?? string.Empty;
                    bool omitYear = edu.TryGetProperty("omit_year_and_faculty_on_cv", out var omitProp)
                                    && omitProp.ValueKind == JsonValueKind.True;
                    string year = omitYear
                        ? string.Empty
                        : (GetString(edu, "graduation_year") ?? GetString(edu, "completion_year") ?? string.Empty);

                    if (!string.IsNullOrWhiteSpace(degree) || !string.IsNullOrWhiteSpace(institution))
                    {
                        profile.Education.Add(new EducationEntry
                        {
                            Degree = degree,
                            Institution = institution,
                            Year = year
                        });
                    }
                }
            }

            // Verified skills (exclude explicitly_absent_skills_do_not_claim!)
            if (root.TryGetProperty("verified_skills", out var skills) && skills.ValueKind == JsonValueKind.Object)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var category in skills.EnumerateObject())
                {
                    if (category.Name.Contains("absent", StringComparison.OrdinalIgnoreCase) ||
                        category.Name.Contains("do_not_claim", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (category.Value.ValueKind != JsonValueKind.Array) continue;
                    foreach (var item in category.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String) continue;
                        string? skill = item.GetString();
                        if (!string.IsNullOrWhiteSpace(skill) && seen.Add(skill))
                        {
                            profile.CoreSkills.Add(skill);
                        }
                    }
                }
            }

            // Experience bricks
            if (root.TryGetProperty("experience_bricks", out var expBricks) && expBricks.ValueKind == JsonValueKind.Array)
            {
                foreach (var brick in expBricks.EnumerateArray())
                {
                    if (brick.ValueKind != JsonValueKind.Object) continue;

                    string start = CleanPlaceholder(GetString(brick, "start_date"));
                    string end = CleanPlaceholder(GetString(brick, "end_date"));
                    string period = !string.IsNullOrWhiteSpace(start) && !string.IsNullOrWhiteSpace(end)
                        ? $"{start} – {end}"
                        : (!string.IsNullOrWhiteSpace(start) ? start : end);

                    var entry = new JobRoleExperience
                    {
                        Company = GetString(brick, "company") ?? string.Empty,
                        Role = GetString(brick, "title") ?? string.Empty,
                        Period = period,
                        Location = GetString(brick, "location") ?? string.Empty,
                        Highlights = new List<string>(),
                        Technologies = new List<string>()
                    };

                    if (brick.TryGetProperty("tech_stack", out var techStack) && techStack.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tech in techStack.EnumerateArray())
                        {
                            if (tech.ValueKind == JsonValueKind.String)
                            {
                                string? t = tech.GetString();
                                if (!string.IsNullOrWhiteSpace(t)) entry.Technologies.Add(t);
                            }
                        }
                    }

                    if (brick.TryGetProperty("xyz_bullets", out var bullets) && bullets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var b in bullets.EnumerateArray())
                        {
                            string? text = b.ValueKind == JsonValueKind.String
                                ? b.GetString()
                                : (b.ValueKind == JsonValueKind.Object ? GetString(b, "text") : null);

                            if (!string.IsNullOrWhiteSpace(text))
                            {
                                entry.Highlights.Add(text);
                            }
                        }
                    }

                    profile.Experience.Add(entry);
                }
            }

            // Narrative bricks (summary + modular bricks)
            if (root.TryGetProperty("narrative_bricks", out var narrative) && narrative.ValueKind == JsonValueKind.Object)
            {
                if (narrative.TryGetProperty("executive_summaries", out var summaries) && summaries.ValueKind == JsonValueKind.Object)
                {
                    profile.ProfessionalSummary = GetString(summaries, "full_stack_ic") ?? string.Empty;
                    foreach (var prop in summaries.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            string? val = prop.Value.GetString();
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                if (string.IsNullOrWhiteSpace(profile.ProfessionalSummary))
                                {
                                    profile.ProfessionalSummary = val;
                                }
                                profile.ModularBricks.Add($"{prop.Name}: {val}");
                            }
                        }
                    }
                }

                if (narrative.TryGetProperty("strategic_competency_pillars", out var pillars) && pillars.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in pillars.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            var items = prop.Value.EnumerateArray()
                                .Where(x => x.ValueKind == JsonValueKind.String)
                                .Select(x => x.GetString())
                                .Where(x => !string.IsNullOrWhiteSpace(x))
                                .ToList();

                            if (items.Count > 0)
                            {
                                profile.ModularBricks.Add($"{prop.Name}: {string.Join("; ", items)}");
                            }
                        }
                    }
                }
            }

            // Cover letter rules
            if (root.TryGetProperty("cover_letter_rules", out var clRules) && clRules.ValueKind == JsonValueKind.Object)
            {
                profile.CoverLetterToneAndStyle = GetString(clRules, "tone") ?? string.Empty;
            }

            return profile;
        }

        private static string? GetString(JsonElement obj, string propertyName)
        {
            if (obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
            return null;
        }

        private static string CleanPlaceholder(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            if (value.Contains("[USER_TO_FILL", StringComparison.OrdinalIgnoreCase)) return string.Empty;
            return value.Trim();
        }

        private static string ComputeSha256(string content)
        {
            using var sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(content));
            return Convert.ToHexString(bytes);
        }

        public void Dispose()
        {
            lock (_syncLock)
            {
                if (_disposed) return;
                _disposed = true;
            }
            StopWatching();
        }

        private sealed class ProfileFileCandidate
        {
            public FileInfo Info { get; init; } = null!;
            public int Version { get; set; }
            public bool HasExplicitVersion { get; set; }
            public int CopyNumber { get; init; }
            public DateTime LastWriteUtc { get; init; }
        }
    }
}
