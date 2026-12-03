using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Google.GenAI;
using Google.GenAI.Types;
using JobHuntingAgent.Configuration;
using JobHuntingAgent.Database;

namespace JobHuntingAgent.Services
{
    /// <summary>
    /// Stateful interactive chat engine backed by Google Gemini.
    /// Injects live workspace, profile-watcher, and active profile JSON context on every turn,
    /// and exposes in-agent tools so Gemini can inspect status, list/update applications,
    /// reload profiles, or process job descriptions on demand.
    /// </summary>
    public class InteractiveChatService
    {
        private const int MaxHistoryMessages = 40;
        private const int MaxToolTurns = 6;

        private readonly GeminiConfig _config;
        private readonly JobApplicationDb _db;
        private readonly ProfileWatcherService _profileWatcher;
        private readonly WorkspaceLearner _learner;
        private readonly JobDescriptionProcessor _processor;
        private readonly List<Content> _history = new();
        private readonly List<Tool> _tools;

        public InteractiveChatService(
            GeminiConfig config,
            JobApplicationDb db,
            ProfileWatcherService profileWatcher,
            WorkspaceLearner learner,
            JobDescriptionProcessor processor)
        {
            _config = config;
            _db = db;
            _profileWatcher = profileWatcher;
            _learner = learner;
            _processor = processor;
            _tools = BuildToolDeclarations();
        }

        public void ClearHistory()
        {
            _history.Clear();
        }

        public async Task<string> SendMessageAsync(string userMessage)
        {
            if (string.IsNullOrWhiteSpace(userMessage))
                return string.Empty;

            if (string.IsNullOrWhiteSpace(_config.ApiKey))
            {
                return "Gemini API key is not configured. Set GEMINI_API_KEY or configure ApiKey in appsettings.json to chat with Gemini.";
            }

            // Ensure a profile is loaded if available
            var activeProfile = _profileWatcher.CurrentProfile ?? await _learner.LearnFromWorkspaceAsync();

            var client = new Client(apiKey: _config.ApiKey);
            int historyRollbackIndex = _history.Count;

            _history.Add(new Content
            {
                Role = "user",
                Parts = new List<Part> { new Part { Text = userMessage } }
            });

            var genConfig = new GenerateContentConfig
            {
                SystemInstruction = new Content
                {
                    Parts = new List<Part> { new Part { Text = BuildSystemInstruction(activeProfile) } }
                },
                Tools = _tools,
                Temperature = 0.3f
            };

            try
            {
                for (int turn = 0; turn < MaxToolTurns; turn++)
                {
                    var response = await client.Models.GenerateContentAsync(
                        model: _config.ModelName,
                        contents: _history,
                        config: genConfig
                    );

                    var candidate = response.Candidates?.FirstOrDefault();
                    if (candidate?.Content == null)
                    {
                        return "Gemini returned an empty response.";
                    }

                    _history.Add(candidate.Content);

                    var functionCalls = candidate.Content.Parts?
                        .Where(p => p.FunctionCall != null)
                        .Select(p => p.FunctionCall!)
                        .ToList();

                    if (functionCalls != null && functionCalls.Any())
                    {
                        var toolResponseParts = new List<Part>();
                        foreach (var call in functionCalls)
                        {
                            string toolName = call.Name ?? string.Empty;
                            var argsDict = call.Args?.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
                            Console.ForegroundColor = ConsoleColor.DarkGray;
                            Console.WriteLine($"[Agent Tool] {toolName}");
                            Console.ResetColor();

                            object toolResult = await ExecuteToolAsync(toolName, argsDict);

                            var responseDict = new Dictionary<string, object> { ["result"] = toolResult };
                            toolResponseParts.Add(new Part
                            {
                                FunctionResponse = new FunctionResponse
                                {
                                    Name = toolName,
                                    Response = responseDict,
                                    Id = call.Id
                                }
                            });
                        }

                        _history.Add(new Content
                        {
                            Role = "user",
                            Parts = toolResponseParts
                        });

                        // Refresh system instruction in case a tool reloaded the profile
                        var refreshedProfile = _profileWatcher.CurrentProfile ?? activeProfile;
                        genConfig.SystemInstruction = new Content
                        {
                            Parts = new List<Part> { new Part { Text = BuildSystemInstruction(refreshedProfile) } }
                        };
                        continue;
                    }

                    string reply = response.Text
                        ?? string.Join("\n", candidate.Content.Parts?
                            .Where(p => !string.IsNullOrWhiteSpace(p.Text))
                            .Select(p => p.Text!) ?? Array.Empty<string>());

                    TrimHistoryIfNeeded();
                    return string.IsNullOrWhiteSpace(reply) ? "(No text response from Gemini)" : reply.Trim();
                }

                TrimHistoryIfNeeded();
                return "Reached maximum tool-execution turns without a final text response.";
            }
            catch (Exception ex)
            {
                // Roll back the failed turn so future messages stay valid
                if (_history.Count > historyRollbackIndex)
                {
                    _history.RemoveRange(historyRollbackIndex, _history.Count - historyRollbackIndex);
                }
                throw new InvalidOperationException($"Gemini request failed: {ex.Message}", ex);
            }
        }

        private string BuildSystemInstruction(CandidateProfile? profile)
        {
            string? activePath = _profileWatcher.CurrentProfilePath ?? profile?.SourceProfilePath ?? profile?.MasterCvPath;
            string activeFileName = !string.IsNullOrWhiteSpace(activePath) ? Path.GetFileName(activePath) : "(none)";
            string profileVersion = profile?.ProfileVersion ?? "unknown";
            string schemaVersion = profile?.SchemaVersion ?? "unknown";
            string lastLoaded = _profileWatcher.LastLoadedUtc?.ToString("yyyy-MM-dd HH:mm:ss 'UTC'") ?? "N/A";
            int appCount = _db.GetApplications().Count;

            string profileContext;
            if (profile != null && !string.IsNullOrWhiteSpace(profile.RawProfileJson))
            {
                profileContext = profile.RawProfileJson;
            }
            else if (profile != null)
            {
                profileContext = JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true });
            }
            else
            {
                profileContext = "(No candidate profile loaded yet.)";
            }

            return $@"You are the interactive AI Job Hunting Console Agent running locally on the user's machine.

Live Agent Runtime State:
- Working / Watched Directory: {_config.WorkDirectory}
- Folder Watcher Active: {_profileWatcher.IsWatching}
- Active Profile File Name: {activeFileName}
- Active Profile Full Path: {activePath ?? "(none)"}
- Active Profile Version: {profileVersion} (schema: {schemaVersion})
- Profile Last Loaded: {lastLoaded}
- Gemini Model: {_config.ModelName}
- Recorded Applications in SQLite DB: {appCount}
- Current Local Date/Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}

Rules:
1. Answer questions clearly, concisely, and accurately using the live runtime state and the Active Candidate Profile JSON below.
2. Treat the Active Candidate Profile JSON as the Single Source of Truth. Never invent skills, languages, degrees, metrics, or employment facts not present in the profile.
3. Respect all confirmed_hard_restrictions and explicitly_absent_skills_do_not_claim in the profile (for example, never claim Hebrew proficiency if proficiency is None).
4. Use the provided tools whenever the user asks to list applications, update application status, reload the profile folder, or process/tailor a job description file or text.

Active Candidate Profile JSON (Single Source of Truth):
{profileContext}";
        }

        private static List<Tool> BuildToolDeclarations()
        {
            return new List<Tool>
            {
                new Tool
                {
                    FunctionDeclarations = new List<FunctionDeclaration>
                    {
                        new FunctionDeclaration
                        {
                            Name = "get_active_profile_info",
                            Description = "Returns live metadata about the currently loaded candidate profile JSON file and folder watcher status.",
                            Parameters = new Schema
                            {
                                Type = Google.GenAI.Types.Type.Object,
                                Properties = new Dictionary<string, Schema>()
                            }
                        },
                        new FunctionDeclaration
                        {
                            Name = "reload_profile",
                            Description = "Re-scans the watched folder for the latest profile JSON file and reloads it.",
                            Parameters = new Schema
                            {
                                Type = Google.GenAI.Types.Type.Object,
                                Properties = new Dictionary<string, Schema>()
                            }
                        },
                        new FunctionDeclaration
                        {
                            Name = "list_applications",
                            Description = "Lists all recorded job applications from the SQLite database.",
                            Parameters = new Schema
                            {
                                Type = Google.GenAI.Types.Type.Object,
                                Properties = new Dictionary<string, Schema>()
                            }
                        },
                        new FunctionDeclaration
                        {
                            Name = "update_application_status",
                            Description = "Updates the status of a job application record by its numeric ID (e.g. Applied, Sent, Interviewing, Rejected).",
                            Parameters = new Schema
                            {
                                Type = Google.GenAI.Types.Type.Object,
                                Properties = new Dictionary<string, Schema>
                                {
                                    ["id"] = new Schema
                                    {
                                        Type = Google.GenAI.Types.Type.Integer,
                                        Description = "The numeric application ID."
                                    },
                                    ["status"] = new Schema
                                    {
                                        Type = Google.GenAI.Types.Type.String,
                                        Description = "New status such as Applied, Sent, Interviewing, Rejected, or Rejected/don't reach (blocks future CV generation for this company)."
                                    }
                                },
                                Required = new List<string> { "id", "status" }
                            }
                        },
                        new FunctionDeclaration
                        {
                            Name = "process_job_description",
                            Description = "Processes a job description (either a file path in the workspace or raw job description text) to validate requirements, check duplicates, generate tailored CV and Cover Letter PDFs, and save the application in SQLite.",
                            Parameters = new Schema
                            {
                                Type = Google.GenAI.Types.Type.Object,
                                Properties = new Dictionary<string, Schema>
                                {
                                    ["filePath"] = new Schema
                                    {
                                        Type = Google.GenAI.Types.Type.String,
                                        Description = "Optional file path (absolute or relative to the working directory) containing the job description."
                                    },
                                    ["content"] = new Schema
                                    {
                                        Type = Google.GenAI.Types.Type.String,
                                        Description = "Optional raw text or HTML of the job description if not reading from a file."
                                    }
                                }
                            }
                        }
                    }
                }
            };
        }

        private async Task<object> ExecuteToolAsync(string toolName, Dictionary<string, object?>? args)
        {
            args ??= new Dictionary<string, object?>();

            switch (toolName.ToLowerInvariant())
            {
                case "get_active_profile_info":
                {
                    var p = _profileWatcher.CurrentProfile;
                    return new
                    {
                        activeProfileFile = _profileWatcher.CurrentProfilePath != null ? Path.GetFileName(_profileWatcher.CurrentProfilePath) : null,
                        activeProfilePath = _profileWatcher.CurrentProfilePath,
                        profileVersion = p?.ProfileVersion,
                        schemaVersion = p?.SchemaVersion,
                        lastLoadedUtc = _profileWatcher.LastLoadedUtc?.ToString("o"),
                        watchingDirectory = _profileWatcher.WatchDirectory,
                        isWatching = _profileWatcher.IsWatching,
                        fullName = p?.FullName,
                        rolesCount = p?.Experience.Count ?? 0,
                        skillsCount = p?.CoreSkills.Count ?? 0
                    };
                }

                case "reload_profile":
                {
                    var reloaded = _profileWatcher.LoadLatestProfile(isHotReload: false, forceReload: true);
                    return new
                    {
                        success = reloaded != null,
                        activeProfileFile = _profileWatcher.CurrentProfilePath != null ? Path.GetFileName(_profileWatcher.CurrentProfilePath) : null,
                        activeProfilePath = _profileWatcher.CurrentProfilePath,
                        profileVersion = reloaded?.ProfileVersion,
                        schemaVersion = reloaded?.SchemaVersion
                    };
                }

                case "list_applications":
                {
                    var apps = _db.GetApplications();
                    return new
                    {
                        count = apps.Count,
                        applications = apps.Select(a => new
                        {
                            a.Id,
                            a.Company,
                            a.Position,
                            a.Location,
                            a.Recruiter,
                            a.DateGenerated,
                            a.Status,
                            a.SubmissionDateTime,
                            a.CvFileName,
                            a.CoverLetterFileName,
                            a.FolderDirectory
                        }).ToList()
                    };
                }

                case "update_application_status":
                {
                    int? id = GetIntArg(args, "id");
                    string? status = GetStringArg(args, "status");
                    if (!id.HasValue || string.IsNullOrWhiteSpace(status))
                    {
                        return new { success = false, error = "Both 'id' and 'status' are required." };
                    }

                    bool updated = _db.UpdateStatus(id.Value, status);
                    return new { success = updated, id = id.Value, status };
                }

                case "process_job_description":
                {
                    string? filePath = GetStringArg(args, "filePath");
                    string? content = GetStringArg(args, "content");

                    JobProcessingResult res;
                    if (!string.IsNullOrWhiteSpace(filePath))
                    {
                        res = await _processor.ProcessJobFileAsync(filePath);
                    }
                    else if (!string.IsNullOrWhiteSpace(content))
                    {
                        res = await _processor.ProcessJobDescriptionAsync(content);
                    }
                    else
                    {
                        return new { success = false, error = "Either 'filePath' or 'content' must be provided." };
                    }

                    return new
                    {
                        res.Success,
                        res.ErrorCode,
                        res.ErrorMessage,
                        res.IsDuplicate,
                        res.ExistingRecordId,
                        res.MissingFields,
                        res.RestrictionViolations,
                        res.MissingRequirements,
                        res.ApplicationId,
                        res.Company,
                        res.Position,
                        res.Location,
                        res.Recruiter,
                        res.DateGenerated,
                        res.FolderDirectory,
                        res.CvPdfPath,
                        res.CoverLetterPdfPath,
                        res.Status
                    };
                }

                default:
                    return new { success = false, error = $"Unknown tool '{toolName}'." };
            }
        }

        private static string? GetStringArg(Dictionary<string, object?> args, string key)
        {
            if (!args.TryGetValue(key, out var val) || val == null) return null;
            if (val is string s) return s;
            if (val is JsonElement je && je.ValueKind == JsonValueKind.String) return je.GetString();
            return val.ToString();
        }

        private static int? GetIntArg(Dictionary<string, object?> args, string key)
        {
            if (!args.TryGetValue(key, out var val) || val == null) return null;
            if (val is int i) return i;
            if (val is long l) return (int)l;
            if (val is double d) return (int)d;
            if (val is JsonElement je)
            {
                if (je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out int parsed)) return parsed;
                if (je.ValueKind == JsonValueKind.String && int.TryParse(je.GetString(), out int fromStr)) return fromStr;
            }
            return int.TryParse(val.ToString(), out int fallback) ? fallback : null;
        }

        private void TrimHistoryIfNeeded()
        {
            while (_history.Count > MaxHistoryMessages)
            {
                _history.RemoveAt(0);
            }
        }
    }
}
