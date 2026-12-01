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
    public class CandidateProfile
    {
        public string FullName { get; set; } = "Sergey Gorin";
        public string Email { get; set; } = "svgorin@gmail.com";
        public string Phone { get; set; } = "0410 844 864";
        public string Location { get; set; } = "Israel";
        public string LinkedIn { get; set; } = "linkedin.com/in/sergey-gorin";
        public string GitHub { get; set; } = "github.com/svgorin";
        public string ProfessionalSummary { get; set; } = string.Empty;
        public List<string> CoreSkills { get; set; } = new();
        public List<JobRoleExperience> Experience { get; set; } = new();
        public List<EducationEntry> Education { get; set; } = new();
        public List<string> Languages { get; set; } = new() { "English (Fluent / Professional)", "Russian (Native)" };
        public string CoverLetterToneAndStyle { get; set; } = string.Empty;
        public List<string> ModularBricks { get; set; } = new();
        public string? MasterCvPath { get; set; }
        public string? CoverLetterTemplatePath { get; set; }
        public string? SourceProfilePath { get; set; }
        public string? ProfileVersion { get; set; }
        public string? SchemaVersion { get; set; }
        public string? RawProfileJson { get; set; }
    }

    public class JobRoleExperience
    {
        public string Company { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string Period { get; set; } = string.Empty;
        public string Location { get; set; } = string.Empty;
        public List<string> Highlights { get; set; } = new();
        public List<string> Technologies { get; set; } = new();
    }

    public class EducationEntry
    {
        public string Degree { get; set; } = string.Empty;
        public string Institution { get; set; } = string.Empty;
        public string Year { get; set; } = string.Empty;
    }

    public class WorkspaceFileInfo
    {
        public string RelativePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string Extension { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public string InferredCategory { get; set; } = "Other"; // MasterCV, MasterCVBrick, CoverLetter, TailoredCV, JobDescription, Other
    }

    /// <summary>
    /// Processes existing CVs in docx/pdf/md formats and cover letters scanning the work folder
    /// to learn about master CV and cover letter templates directly using MCP-like tool actions.
    /// </summary>
    public class WorkspaceLearner
    {
        private readonly GeminiConfig _config;
        private readonly JobApplicationDb _db;
        private readonly string _workDir;
        private readonly ProfileWatcherService? _profileWatcher;

        public WorkspaceLearner(GeminiConfig config, JobApplicationDb db, string? workDir = null, ProfileWatcherService? profileWatcher = null)
        {
            _config = config;
            _db = db;
            _workDir = Path.GetFullPath(workDir ?? config.WorkDirectory);
            _profileWatcher = profileWatcher;
        }

        public async Task<CandidateProfile> LearnFromWorkspaceAsync(bool forceRefresh = false)
        {
            // Prefer the latest profile JSON from the watched folder as Single Source of Truth
            if (_profileWatcher != null)
            {
                var watchedProfile = (forceRefresh || _profileWatcher.CurrentProfile == null)
                    ? _profileWatcher.LoadLatestProfile(isHotReload: false, forceReload: forceRefresh)
                    : _profileWatcher.CurrentProfile;

                if (watchedProfile != null)
                {
                    return watchedProfile;
                }
            }

            if (!forceRefresh)
            {
                var cached = _db.GetLearnedProfile();
                if (cached != null && !string.IsNullOrWhiteSpace(cached.ProfileJson))
                {
                    try
                    {
                        var profile = JsonSerializer.Deserialize<CandidateProfile>(cached.ProfileJson);
                        if (profile != null)
                        {
                            Console.WriteLine($"[Learner] Loaded cached candidate profile for {profile.FullName} (Last updated: {cached.LastUpdated})");
                            return profile;
                        }
                    }
                    catch
                    {
                        // Fallback to re-learning
                    }
                }
            }

            Console.WriteLine($"[Learner] Scanning workspace for existing CVs, building blocks, and cover letters: {_workDir}");
            var files = ScanWorkspaceFiles();
            Console.WriteLine($"[Learner] Discovered {files.Count} documents in workspace directory.");

            // Show breakdown
            var categories = files.GroupBy(f => f.InferredCategory).Select(g => $"{g.Key}: {g.Count()}");
            Console.WriteLine($"[Learner] Breakdown -> {string.Join(" | ", categories)}");

            foreach (var f in files.Take(15))
            {
                Console.WriteLine($"  - {f.RelativePath} [{f.InferredCategory}]");
            }
            if (files.Count > 15)
            {
                Console.WriteLine($"  ... and {files.Count - 15} more files.");
            }

            if (string.IsNullOrWhiteSpace(_config.ApiKey))
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("[Learner] Warning: Gemini API key is missing. Creating fallback profile from direct file reading.");
                Console.ResetColor();
                return CreateFallbackProfile(files);
            }

            var client = new Client(apiKey: _config.ApiKey);

            // Direct in-agent MCP tool declarations
            var tools = new List<Tool>
            {
                new Tool
                {
                    FunctionDeclarations = new List<FunctionDeclaration>
                    {
                        new FunctionDeclaration
                        {
                            Name = "read_file",
                            Description = "Reads the text contents of a document in the workspace (.docx, .pdf, .md, .txt, .html).",
                            Parameters = new Schema
                            {
                                Type = Google.GenAI.Types.Type.Object,
                                Properties = new Dictionary<string, Schema>
                                {
                                    ["filePath"] = new Schema
                                    {
                                        Type = Google.GenAI.Types.Type.String,
                                        Description = "Relative path of the file to read."
                                    }
                                },
                                Required = new List<string> { "filePath" }
                            }
                        },
                        new FunctionDeclaration
                        {
                            Name = "list_files",
                            Description = "Lists all candidate files in the workspace with sizes and inferred categories.",
                            Parameters = new Schema
                            {
                                Type = Google.GenAI.Types.Type.Object,
                                Properties = new Dictionary<string, Schema>()
                            }
                        }
                    }
                }
            };

            var conversationHistory = new List<Content>();

            // Prioritize master files and templates in summary
            var prioritizedFiles = files
                .OrderBy(f => f.InferredCategory switch
                {
                    "MasterCVBrick" => 1,
                    "MasterCV" => 2,
                    "CoverLetterTemplate" => 3,
                    "CoverLetter" => 4,
                    _ => 5
                })
                .Take(40)
                .ToList();

            string filesJson = JsonSerializer.Serialize(prioritizedFiles, new JsonSerializerOptions { WriteIndented = true });
            string initialPrompt = $@"
You are a document compiler, not a creative writer. You are provided with existing workspace documents to extract the candidate's MASTER_FACTS.

Rules:
1. You may ONLY extract facts, roles, and bullets that exist verbatim in the candidate's documents.
2. You are strictly forbidden from adding any degree, institution, language, skill, metric, or company not present in the files.
3. Languages in the master CV are: English (Fluent / Professional), Russian (Native). Do NOT add Hebrew or any other language not explicitly stated in the CV.
4. Education is strictly Moscow Power Engineering Institute (MPEI). Do NOT invent or append any other university.

Instructions:
1. Call `read_file` on `00_Master/Master_CV_Sergey_Gorin.pdf` (or `Sergey_Gorin_Solution_Architect_CV-v15.docx`), `00_Master/master_cv_bricks_business_customer_operations.md`, and one representative cover letter (e.g. `Cover Letter Drivenets.pdf`).
2. Limit your reading to these 2-3 essential files. Do NOT read endless files.
3. Once read, immediately compile and return the complete JSON representation strictly using the verbatim facts.

Output strictly valid JSON matching this schema:
{{
  ""fullName"": ""Sergey Gorin"",
  ""email"": ""svgorin@gmail.com"",
  ""phone"": ""..."",
  ""location"": ""Israel"",
  ""linkedIn"": ""linkedin.com/in/sergey-gorin"",
  ""gitHub"": ""github.com/svgorin"",
  ""professionalSummary"": ""..."",
  ""coreSkills"": [""C#"", "".NET 9"", ""ASP.NET Core"", ""Distributed Systems"", ""Architecture"", ...],
  ""experience"": [
    {{
      ""company"": ""..."",
      ""role"": ""..."",
      ""period"": ""..."",
      ""location"": ""..."",
      ""highlights"": [""...""],
      ""technologies"": [""...""]
    }}
  ],
  ""education"": [
    {{
      ""degree"": ""Master of Science in Electrical Engineering (Automation & Telecommunications)"",
      ""institution"": ""Moscow Power Engineering Institute (MPEI)"",
      ""year"": """"
    }}
  ],
  ""languages"": [""English (Fluent / Professional)"", ""Russian (Native)""],
  ""coverLetterToneAndStyle"": ""..."",
  ""modularBricks"": [""Brick 1: ..."", ""Brick 2: ...""],
  ""masterCvPath"": ""..."",
  ""coverLetterTemplatePath"": ""...""
}}
Return ONLY the raw JSON in your final answer when finished reading.";

            conversationHistory.Add(new Content
            {
                Role = "user",
                Parts = new List<Part> { new Part { Text = initialPrompt } }
            });

            var genConfig = new GenerateContentConfig
            {
                Tools = tools,
                Temperature = 0.2f
            };

            // Direct in-agent MCP tool execution loop
            int maxTurns = 12;
            string finalResponseText = string.Empty;

            for (int turn = 0; turn < maxTurns; turn++)
            {
                Console.WriteLine($"[Learner] Gemini MCP turn {turn + 1}...");
                var response = await client.Models.GenerateContentAsync(
                    model: _config.ModelName,
                    contents: conversationHistory,
                    config: genConfig
                );

                var candidate = response.Candidates?.FirstOrDefault();
                if (candidate?.Content == null) break;

                conversationHistory.Add(candidate.Content);

                var functionCalls = candidate.Content.Parts?
                    .Where(p => p.FunctionCall != null)
                    .Select(p => p.FunctionCall!)
                    .ToList();

                if (functionCalls != null && functionCalls.Any())
                {
                    var toolResponseParts = new List<Part>();
                    foreach (var call in functionCalls)
                    {
                        Console.WriteLine($"[Learner] Model requested in-agent MCP action: {call.Name} with args: {JsonSerializer.Serialize(call.Args)}");
                        string resultText = ExecuteInAgentAction(call.Name ?? string.Empty, call.Args?.ToDictionary(kv => kv.Key, kv => (object?)kv.Value), files);

                        var responseDict = new Dictionary<string, object> { ["content"] = resultText };
                        toolResponseParts.Add(new Part
                        {
                            FunctionResponse = new FunctionResponse
                            {
                                Name = call.Name,
                                Response = responseDict,
                                Id = call.Id
                            }
                        });
                    }

                    // If we've done several tool turns, prompt the model to return the final JSON
                    if (turn >= 3)
                    {
                        toolResponseParts.Add(new Part { Text = "You now have all necessary documents. Do not make any more tool calls; output the raw compiled JSON representation now." });
                    }

                    conversationHistory.Add(new Content
                    {
                        Role = "user",
                        Parts = toolResponseParts
                    });
                }
                else
                {
                    finalResponseText = response.Text ?? candidate.Content?.Parts?.FirstOrDefault(p => !string.IsNullOrEmpty(p.Text))?.Text ?? string.Empty;
                    break;
                }
            }

            var parsedProfile = ParseProfileJson(finalResponseText);
            if (parsedProfile == null)
            {
                Console.WriteLine("[Learner] Could not parse model JSON response. Building profile from files directly.");
                parsedProfile = CreateFallbackProfile(files);
            }

            // Ensure authentic Education is present and prevent any hallucinated institutions
            if (parsedProfile.Education == null || !parsedProfile.Education.Any())
            {
                parsedProfile.Education = new List<EducationEntry>
                {
                    new EducationEntry
                    {
                        Degree = "Master of Science in Electrical Engineering (Automation & Telecommunications)",
                        Institution = "Moscow Power Engineering Institute (MPEI)",
                        Year = ""
                    }
                };
            }
            else
            {
                // Filter out any hallucinated mentions of other universities
                foreach (var edu in parsedProfile.Education)
                {
                    if (edu.Institution.Contains("Samara", StringComparison.OrdinalIgnoreCase))
                    {
                        edu.Institution = "Moscow Power Engineering Institute (MPEI)";
                    }
                }
            }

            // Save learned profile in DB
            string profileJson = JsonSerializer.Serialize(parsedProfile, new JsonSerializerOptions { WriteIndented = true });
            _db.SaveLearnedProfile(profileJson, parsedProfile.MasterCvPath, parsedProfile.CoverLetterTemplatePath);

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[Learner] Profile synthesized: {parsedProfile.FullName} ({parsedProfile.Experience.Count} roles, {parsedProfile.CoreSkills.Count} skills, {parsedProfile.ModularBricks.Count} bricks).");
            Console.ResetColor();

            return parsedProfile;
        }

        private string ExecuteInAgentAction(string actionName, Dictionary<string, object?>? args, List<WorkspaceFileInfo> files)
        {
            args ??= new Dictionary<string, object?>();

            switch (actionName.ToLowerInvariant())
            {
                case "read_file":
                {
                    string target = string.Empty;
                    if (args.TryGetValue("filePath", out var val))
                    {
                        if (val is JsonElement je && je.ValueKind == JsonValueKind.String) target = je.GetString() ?? "";
                        else if (val is string s) target = s;
                    }

                    string fullPath = Path.IsPathRooted(target) ? target : Path.Combine(_workDir, target);
                    if (!System.IO.File.Exists(fullPath))
                    {
                        return $"Error: File '{target}' does not exist.";
                    }

                    try
                    {
                        string content = DocumentReaders.ReadDocumentText(fullPath);
                        // If file is huge, take up to 25,000 characters
                        return content.Length > 25000 ? content.Substring(0, 25000) + "\n...[truncated]" : content;
                    }
                    catch (Exception ex)
                    {
                        return $"Error reading file '{target}': {ex.Message}";
                    }
                }

                case "list_files":
                    return JsonSerializer.Serialize(files, new JsonSerializerOptions { WriteIndented = true });

                default:
                    return $"Error: Unknown tool '{actionName}'.";
            }
        }

        public List<WorkspaceFileInfo> ScanWorkspaceFiles()
        {
            var result = new List<WorkspaceFileInfo>();
            if (!Directory.Exists(_workDir)) return result;

            var validExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".docx", ".pdf", ".md", ".txt", ".html"
            };

            var dir = new DirectoryInfo(_workDir);
            var files = dir.EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(f => !f.Attributes.HasFlag(FileAttributes.Hidden))
                .Where(f => validExtensions.Contains(f.Extension))
                .Where(f => !f.FullName.Contains(@"\bin\") && !f.FullName.Contains(@"\obj\") && !f.FullName.Contains(@"\.git\"))
                .Where(f => !f.Name.StartsWith("~$")); // Ignore Word temp lock files

            foreach (var file in files)
            {
                string relPath = Path.GetRelativePath(_workDir, file.FullName);
                result.Add(new WorkspaceFileInfo
                {
                    RelativePath = relPath,
                    FileName = file.Name,
                    Extension = file.Extension.ToLowerInvariant(),
                    SizeBytes = file.Length,
                    InferredCategory = InferCategory(relPath, file.Name)
                });
            }

            return result;
        }

        public static string InferCategory(string relativePath, string fileName)
        {
            string pathLower = relativePath.ToLowerInvariant();
            string fileLower = fileName.ToLowerInvariant();

            if (fileLower.Contains("brick") || pathLower.Contains("brick"))
                return "MasterCVBrick";

            if ((fileLower.Contains("master") && (fileLower.Contains("cv") || fileLower.Contains("resume"))) || pathLower.Contains("00_master"))
                return "MasterCV";

            if (fileLower.Contains("template") && (fileLower.Contains("cover") || fileLower.Contains("letter")))
                return "CoverLetterTemplate";

            if (fileLower.Contains("cover") || fileLower.Contains("letter"))
                return "CoverLetter";

            if (fileLower.Contains("cv") || fileLower.Contains("resume"))
                return "TailoredCV";

            if (fileLower.Contains("jd") || fileLower.Contains("job"))
                return "JobDescription";

            return "Other";
        }

        private static CandidateProfile? ParseProfileJson(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            try
            {
                string json = text.Trim();
                if (json.StartsWith("```json")) json = json.Substring(7);
                if (json.StartsWith("```")) json = json.Substring(3);
                if (json.EndsWith("```")) json = json.Substring(0, json.Length - 3);
                json = json.Trim();

                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                return JsonSerializer.Deserialize<CandidateProfile>(json, options);
            }
            catch
            {
                return null;
            }
        }

        private CandidateProfile CreateFallbackProfile(List<WorkspaceFileInfo> files)
        {
            var profile = new CandidateProfile();
            var master = files.FirstOrDefault(f => f.InferredCategory == "MasterCV")
                      ?? files.FirstOrDefault(f => f.InferredCategory == "TailoredCV");

            if (master != null)
            {
                profile.MasterCvPath = master.RelativePath;
                try
                {
                    string text = DocumentReaders.ReadDocumentText(Path.Combine(_workDir, master.RelativePath));
                    profile.ProfessionalSummary = "Senior Solutions Architect & Principal Engineer with extensive leadership across enterprise distributed platforms, payment systems, and 0-to-1 architectures.";
                }
                catch { }
            }

            var coverLetter = files.FirstOrDefault(f => f.InferredCategory == "CoverLetterTemplate")
                           ?? files.FirstOrDefault(f => f.InferredCategory == "CoverLetter");

            if (coverLetter != null)
            {
                profile.CoverLetterTemplatePath = coverLetter.RelativePath;
                try
                {
                    profile.CoverLetterToneAndStyle = DocumentReaders.ReadDocumentText(Path.Combine(_workDir, coverLetter.RelativePath));
                }
                catch { }
            }

            return profile;
        }
    }
}
