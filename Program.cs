using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using JobHuntingAgent.Configuration;
using JobHuntingAgent.Database;
using JobHuntingAgent.Services;

namespace JobHuntingAgent
{
    public class Program
    {
        public static async Task Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            PrintBanner();

            // Step 1: Configuration & Gemini Key
            var config = GeminiConfig.Resolve(args);
            Console.WriteLine($"[Config] Working Directory: {config.WorkDirectory}");
            Console.WriteLine($"[Config] Gemini Model: {config.ModelName}");
            if (!string.IsNullOrWhiteSpace(config.ApiKey))
            {
                string maskedKey = config.ApiKey.Length > 8
                    ? $"{config.ApiKey.Substring(0, 4)}...{config.ApiKey.Substring(config.ApiKey.Length - 4)}"
                    : "***";
                Console.ForegroundColor = ConsoleColor.Green;
                string sourceNote = string.IsNullOrWhiteSpace(config.ApiKeySource) ? "" : $" (source: {config.ApiKeySource})";
                Console.WriteLine($"[Config] Gemini API Key loaded successfully: {maskedKey}{sourceNote}");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("[Config] Warning: No Gemini API Key found. You can set GEMINI_API_KEY environment variable or ensure FancyApp appsettings.json is available.");
                Console.ResetColor();
            }

            // Step 2: Database Initialization
            string dbPath = Path.Combine(config.WorkDirectory, "jobhunting.db");
            var db = new JobApplicationDb(dbPath);
            Console.WriteLine($"[Database] SQLite database initialized at: {dbPath}");

            // Step 3: Profile Watcher (picks up latest profile JSON on launch & watches folder)
            bool interactivePromptActive = false;
            using var profileWatcher = new ProfileWatcherService(config.WorkDirectory, db);
            profileWatcher.ProfileLoaded += (_, e) =>
            {
                string versionTag = !string.IsNullOrWhiteSpace(e.Version) ? e.Version : "unversioned";
                string schemaTag = !string.IsNullOrWhiteSpace(e.Profile.SchemaVersion) ? $", schema {e.Profile.SchemaVersion}" : "";

                if (e.IsHotReload && interactivePromptActive)
                {
                    Console.WriteLine();
                }

                Console.ForegroundColor = e.IsHotReload ? ConsoleColor.Cyan : ConsoleColor.Green;
                string prefix = e.IsHotReload ? "[Watcher] New/updated profile detected" : "[Profile] Loaded latest profile JSON";
                Console.WriteLine($"{prefix}: {e.FileName} ({versionTag}{schemaTag}) — {e.Profile.FullName} ({e.Profile.Experience.Count} roles, {e.Profile.CoreSkills.Count} skills)");
                Console.ResetColor();

                if (e.IsHotReload && interactivePromptActive)
                {
                    Console.Write("\nJobHunting-Agent> ");
                }
            };

            // Step 4: Workspace Learner (uses ProfileWatcher first, falls back to workspace document scan)
            var learner = new WorkspaceLearner(config, db, config.WorkDirectory, profileWatcher);

            // Step 5: Job Description Processor
            var processor = new JobDescriptionProcessor(config, db, learner, config.WorkDirectory);

            // Step 6: Interactive Gemini Chat Service
            var chatService = new InteractiveChatService(config, db, profileWatcher, learner, processor);

            // Command Line Argument Handling (ignore --dir/-d/-w and their values when detecting mode)
            var positionalArgs = ExtractPositionalArgs(args);
            if (positionalArgs.Count > 0 && !positionalArgs[0].StartsWith("--server") && !positionalArgs[0].StartsWith("-s"))
            {
                string firstArg = positionalArgs[0];

                if (firstArg == "--scan" || firstArg == "-scan")
                {
                    Console.WriteLine("\n[Agent] Running isolated workspace learning method...");
                    var profile = await learner.LearnFromWorkspaceAsync(forceRefresh: true);
                    PrintProfileSummary(profile, profileWatcher);
                    return;
                }

                if (firstArg == "--help" || firstArg == "-h" || firstArg == "/?")
                {
                    PrintHelp();
                    return;
                }

                // File passed directly: process file immediately
                string targetFile = firstArg;
                Console.WriteLine($"\n[Agent] Processing job description from file: '{targetFile}'...");

                // Pick up latest profile JSON (or fall back to workspace scan) on launch
                await learner.LearnFromWorkspaceAsync();

                var result = await processor.ProcessJobFileAsync(targetFile);
                PrintResultSummary(result);
                return;
            }

            // Web Server & Interactive Agent Mode
            // 1. Pick up latest profile JSON on launch (falling back to workspace CV/template scan if none exists)
            Console.WriteLine("\n[Agent] Checking workspace for latest profile JSON on launch...");
            var launchProfile = profileWatcher.LoadLatestProfile();
            if (launchProfile == null)
            {
                Console.WriteLine("[Agent] No profile JSON found in workspace; falling back to scanning master CVs and templates...");
                await learner.LearnFromWorkspaceAsync();
            }

            // 2. Begin watching the workspace folder for new/updated profile JSON files
            profileWatcher.StartWatching();
            if (profileWatcher.IsWatching)
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine($"[Watcher] Watching folder for new profile JSON files: {profileWatcher.WatchDirectory}");
                Console.ResetColor();
            }

            // 3. Start REST Web API (for Chrome Extension JD posting)
            int port = ResolvePort(args, defaultPort: 5005);
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
            {
                Args = args
            });

            builder.WebHost.UseKestrelCore();
            builder.WebHost.UseKestrel(opts =>
            {
                opts.ListenAnyIP(port);
            });

            // Add services
            builder.Services.AddRouting();
            builder.Services.AddCors(options =>
            {
                options.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
            });
            builder.Services.AddSingleton(config);
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton(profileWatcher);
            builder.Services.AddSingleton(learner);
            builder.Services.AddSingleton(processor);
            builder.Services.AddSingleton(chatService);

            var app = builder.Build();
            app.UseCors();

            // Expose REST method for Chrome Extension JD posting
            app.MapPost("/api/job-description", async (HttpContext context, JobDescriptionProcessor proc) =>
            {
                try
                {
                    string rawBody = string.Empty;
                    string? sourceUrl = null;

                    if (context.Request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        using var reader = new StreamReader(context.Request.Body);
                        string json = await reader.ReadToEndAsync();
                        try
                        {
                            using var doc = JsonDocument.Parse(json);
                            if (doc.RootElement.TryGetProperty("content", out var contentProp))
                            {
                                rawBody = contentProp.GetString() ?? string.Empty;
                            }
                            else if (doc.RootElement.TryGetProperty("text", out var textProp))
                            {
                                rawBody = textProp.GetString() ?? string.Empty;
                            }
                            else if (doc.RootElement.TryGetProperty("html", out var htmlProp))
                            {
                                rawBody = htmlProp.GetString() ?? string.Empty;
                            }

                            if (doc.RootElement.TryGetProperty("sourceUrl", out var urlProp))
                            {
                                sourceUrl = urlProp.GetString();
                            }
                        }
                        catch (JsonException jex)
                        {
                            return Results.BadRequest(new
                            {
                                success = false,
                                errorCode = "INVALID_JSON",
                                error = $"Invalid JSON request payload: {jex.Message}"
                            });
                        }
                    }
                    else
                    {
                        using var reader = new StreamReader(context.Request.Body);
                        rawBody = await reader.ReadToEndAsync();
                    }

                    if (string.IsNullOrWhiteSpace(rawBody))
                    {
                        return Results.BadRequest(new
                        {
                            success = false,
                            errorCode = "EMPTY_CONTENT",
                            error = "Job description content is empty.",
                            missingFields = new[] { "content" }
                        });
                    }

                    var result = await proc.ProcessJobDescriptionAsync(rawBody, sourceUrl, context.RequestAborted);
                    return BuildJobProcessingHttpResult(result);
                }
                catch (OperationCanceledException)
                {
                    if (context.RequestAborted.IsCancellationRequested)
                    {
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.WriteLine("[API] /api/job-description request aborted by client.");
                        Console.ResetColor();
                        return Results.Json(new
                        {
                            success = false,
                            errorCode = "REQUEST_ABORTED",
                            error = "Request was cancelled by the client."
                        }, statusCode: 499);
                    }

                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine("[API Error] /api/job-description timed out waiting for Gemini.");
                    Console.ResetColor();
                    return Results.Json(new
                    {
                        success = false,
                        errorCode = "GATEWAY_TIMEOUT",
                        error = "Gemini processing timed out. Please retry."
                    }, statusCode: StatusCodes.Status504GatewayTimeout);
                }
                catch (Exception ex)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"[API Error] /api/job-description unhandled exception: {ex.Message}");
                    Console.ResetColor();
                    return Results.Json(new
                    {
                        success = false,
                        errorCode = "INTERNAL_ERROR",
                        error = ex.Message
                    }, statusCode: StatusCodes.Status500InternalServerError);
                }
            });

            // Also expose /api/tailor as an alias
            app.MapPost("/api/tailor", async (HttpContext ctx, JobDescriptionProcessor proc) =>
            {
                try
                {
                    using var reader = new StreamReader(ctx.Request.Body);
                    string text = await reader.ReadToEndAsync(ctx.RequestAborted);
                    var result = await proc.ProcessJobDescriptionAsync(text, null, ctx.RequestAborted);
                    return BuildJobProcessingHttpResult(result);
                }
                catch (OperationCanceledException)
                {
                    if (ctx.RequestAborted.IsCancellationRequested)
                    {
                        return Results.Json(new
                        {
                            success = false,
                            errorCode = "REQUEST_ABORTED",
                            error = "Request was cancelled by the client."
                        }, statusCode: 499);
                    }

                    return Results.Json(new
                    {
                        success = false,
                        errorCode = "GATEWAY_TIMEOUT",
                        error = "Gemini processing timed out. Please retry."
                    }, statusCode: StatusCodes.Status504GatewayTimeout);
                }
                catch (Exception ex)
                {
                    return Results.Json(new
                    {
                        success = false,
                        errorCode = "INTERNAL_ERROR",
                        error = ex.Message
                    }, statusCode: StatusCodes.Status500InternalServerError);
                }
            });

            // Status endpoint
            app.MapGet("/api/status", (JobApplicationDb database, ProfileWatcherService watcher) =>
            {
                var apps = database.GetApplications();
                var profile = database.GetLearnedProfile();
                var activeProfile = watcher.CurrentProfile;
                return Results.Ok(new
                {
                    status = "Ready",
                    port = port,
                    totalApplications = apps.Count,
                    hasLearnedProfile = activeProfile != null || profile != null,
                    lastProfileUpdate = watcher.LastLoadedUtc?.ToString("o") ?? profile?.LastUpdated,
                    activeProfileFile = watcher.CurrentProfilePath != null ? Path.GetFileName(watcher.CurrentProfilePath) : null,
                    activeProfileVersion = activeProfile?.ProfileVersion,
                    watchingFolder = watcher.WatchDirectory,
                    isWatching = watcher.IsWatching
                });
            });

            // List applications endpoint
            app.MapGet("/api/applications", (JobApplicationDb database) =>
            {
                return Results.Ok(database.GetApplications());
            });

            // Processing metrics & throughput summary endpoint
            app.MapGet("/api/metrics", (HttpContext ctx, JobApplicationDb database) =>
            {
                int limit = 50;
                if (int.TryParse(ctx.Request.Query["limit"].ToString(), out int parsedLimit) && parsedLimit > 0)
                {
                    limit = parsedLimit;
                }

                return Results.Ok(new
                {
                    summary = database.GetMetricsSummary(),
                    recent = database.GetMetrics(limit)
                });
            });

            // Browse or export decompressed Job Description stored as binary BLOB in SQLite
            app.MapGet("/api/applications/{id:int}/jd", (int id, HttpContext ctx, JobApplicationDb database) =>
            {
                var result = database.GetDecompressedJobDescription(id);
                if (result == null)
                {
                    return Results.NotFound(new
                    {
                        success = false,
                        errorCode = "NOT_FOUND",
                        error = $"Application #{id} not found."
                    });
                }

                var (record, jdText) = result.Value;
                if (string.IsNullOrWhiteSpace(jdText))
                {
                    return Results.NotFound(new
                    {
                        success = false,
                        errorCode = "JD_NOT_FOUND",
                        error = $"No job description text stored for application #{id}."
                    });
                }

                bool download = ctx.Request.Query["download"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase)
                             || ctx.Request.Query["export"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);

                if (download)
                {
                    string safeName = SanitizeExportFileName($"JD_{record.Company}_{record.Position}.txt");
                    byte[] bytes = System.Text.Encoding.UTF8.GetBytes(jdText);
                    return Results.File(bytes, "text/plain; charset=utf-8", safeName);
                }

                return Results.Ok(new
                {
                    success = true,
                    id = record.Id,
                    company = record.Company,
                    position = record.Position,
                    location = record.Location,
                    recruiter = record.Recruiter,
                    dateGenerated = record.DateGenerated,
                    sourceUrl = record.SourceUrl,
                    jobDescriptionPath = record.JobDescriptionPath,
                    jobDescriptionCompressedBytes = record.JobDescriptionCompressedBytes,
                    jobDescription = jdText
                });
            });

            // Download decompressed CV PDF stored as binary BLOB in SQLite
            app.MapGet("/api/applications/{id:int}/cv", (int id, JobApplicationDb database) =>
            {
                var result = database.GetDecompressedCvPdf(id);
                if (result == null)
                {
                    return Results.NotFound(new
                    {
                        success = false,
                        errorCode = "NOT_FOUND",
                        error = $"Application #{id} not found."
                    });
                }

                if (result.Value.PdfBytes == null || result.Value.PdfBytes.Length == 0)
                {
                    return Results.NotFound(new
                    {
                        success = false,
                        errorCode = "CV_NOT_FOUND",
                        error = $"No CV PDF binary found for application #{id}."
                    });
                }

                return Results.File(result.Value.PdfBytes, "application/pdf", result.Value.FileName);
            });

            // Download decompressed Cover Letter PDF stored as binary BLOB in SQLite
            app.MapGet("/api/applications/{id:int}/cover-letter", (int id, JobApplicationDb database) =>
            {
                var result = database.GetDecompressedCoverLetterPdf(id);
                if (result == null)
                {
                    return Results.NotFound(new
                    {
                        success = false,
                        errorCode = "NOT_FOUND",
                        error = $"Application #{id} not found."
                    });
                }

                if (result.Value.PdfBytes == null || result.Value.PdfBytes.Length == 0)
                {
                    return Results.NotFound(new
                    {
                        success = false,
                        errorCode = "COVER_LETTER_NOT_FOUND",
                        error = $"No Cover Letter PDF binary found for application #{id}."
                    });
                }

                return Results.File(result.Value.PdfBytes, "application/pdf", result.Value.FileName);
            });

            // Update status endpoint (Applied, Sent, Interviewing, Rejected)
            app.MapPatch("/api/applications/{id:int}/status", (int id, HttpContext ctx, JobApplicationDb database) =>
            {
                string status = ctx.Request.Query["status"].ToString();
                if (string.IsNullOrWhiteSpace(status))
                {
                    return Results.BadRequest(new
                    {
                        success = false,
                        errorCode = "INVALID_REQUEST",
                        error = "Query parameter 'status' is required."
                    });
                }

                string? submissionDate = ctx.Request.Query.ContainsKey("submissionDate")
                    ? ctx.Request.Query["submissionDate"].ToString()
                    : (status.Equals("Sent", StringComparison.OrdinalIgnoreCase) || status.Equals("Applied", StringComparison.OrdinalIgnoreCase)
                        ? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                        : null);

                bool updated = database.UpdateStatus(id, status, submissionDate);
                return updated
                    ? Results.Ok(new { success = true, id, status, submissionDateTime = submissionDate })
                    : Results.NotFound(new { success = false, errorCode = "NOT_FOUND", error = $"Application #{id} not found." });
            });

            // Delete application endpoint
            app.MapDelete("/api/applications/{id:int}", (int id, JobApplicationDb database) =>
            {
                var deleted = database.DeleteApplication(id);
                if (deleted == null)
                {
                    return Results.NotFound(new
                    {
                        success = false,
                        errorCode = "NOT_FOUND",
                        error = $"Application #{id} not found."
                    });
                }

                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[Database] Deleted application #{deleted.Id} ({deleted.Company} - {deleted.Position}).");
                Console.ResetColor();

                return Results.Ok(new
                {
                    success = true,
                    id = deleted.Id,
                    company = deleted.Company,
                    position = deleted.Position
                });
            });

            // File download endpoint for CV and Cover Letter
            app.MapGet("/api/files/download", (HttpContext ctx, GeminiConfig cfg) =>
            {
                string? filePath = ctx.Request.Query["path"].ToString();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return Results.BadRequest(new
                    {
                        success = false,
                        errorCode = "INVALID_REQUEST",
                        error = "Path query parameter is required."
                    });
                }

                string fullPath = Path.IsPathRooted(filePath) ? filePath : Path.Combine(cfg.WorkDirectory, filePath);
                if (!File.Exists(fullPath))
                {
                    return Results.NotFound(new
                    {
                        success = false,
                        errorCode = "FILE_NOT_FOUND",
                        error = $"File not found: {filePath}"
                    });
                }

                string fileName = Path.GetFileName(fullPath);
                string ext = Path.GetExtension(fullPath).ToLowerInvariant();
                string contentType = ext switch
                {
                    ".pdf" => "application/pdf",
                    ".txt" => "text/plain; charset=utf-8",
                    ".md" => "text/markdown; charset=utf-8",
                    ".json" => "application/json; charset=utf-8",
                    _ => "application/octet-stream"
                };
                return Results.File(fullPath, contentType, fileName);
            });

            // Start Kestrel web server in background
            var webTask = app.RunAsync();

            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"\n[Server] REST API listening at: http://localhost:{port}");
            Console.WriteLine($"[Server] Ready to receive job descriptions from Chrome Extension at POST http://localhost:{port}/api/job-description");
            Console.ResetColor();

            // Graceful Ctrl+C handling
            var shutdownRequested = false;
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                shutdownRequested = true;
                interactivePromptActive = false;
                Console.WriteLine("\n[Agent] Interrupt received. Shutting down gracefully...");
                profileWatcher.StopWatching();
                try { app.StopAsync().GetAwaiter().GetResult(); } catch { }
                Environment.Exit(0);
            };

            // Interactive CLI loop
            PrintHelp();
            interactivePromptActive = true;

            while (!shutdownRequested)
            {
                Console.Write("\nJobHunting-Agent> ");
                string? input = Console.ReadLine()?.Trim();
                if (input == null)
                {
                    // Stdin closed (e.g. non-interactive / piped execution)
                    interactivePromptActive = false;
                    profileWatcher.StopWatching();
                    await app.StopAsync();
                    break;
                }
                if (string.IsNullOrWhiteSpace(input)) continue;

                // Built-in slash commands (graceful exit and local controls)
                if (input.Equals("/exit", StringComparison.OrdinalIgnoreCase)
                    || input.Equals("/quit", StringComparison.OrdinalIgnoreCase)
                    || input.Equals("exit", StringComparison.OrdinalIgnoreCase)
                    || input.Equals("quit", StringComparison.OrdinalIgnoreCase))
                {
                    interactivePromptActive = false;
                    Console.WriteLine("[Agent] Shutting down gracefully...");
                    profileWatcher.StopWatching();
                    await app.StopAsync();
                    break;
                }

                if (input.Equals("/help", StringComparison.OrdinalIgnoreCase) || input.Equals("help", StringComparison.OrdinalIgnoreCase))
                {
                    PrintHelp();
                    continue;
                }

                if (input.Equals("/clear", StringComparison.OrdinalIgnoreCase))
                {
                    chatService.ClearHistory();
                    Console.WriteLine("[Agent] Gemini conversation history cleared.");
                    continue;
                }

                if (input.Equals("/profile", StringComparison.OrdinalIgnoreCase))
                {
                    var current = profileWatcher.CurrentProfile ?? await learner.LearnFromWorkspaceAsync();
                    PrintProfileSummary(current, profileWatcher);
                    continue;
                }

                if (input.Equals("/scan", StringComparison.OrdinalIgnoreCase))
                {
                    var refreshed = await learner.LearnFromWorkspaceAsync(forceRefresh: true);
                    PrintProfileSummary(refreshed, profileWatcher);
                    continue;
                }

                if (input.Equals("/metrics", StringComparison.OrdinalIgnoreCase))
                {
                    var summary = db.GetMetricsSummary();
                    var recent = db.GetMetrics(10);
                    Console.WriteLine("\n--- Processing Metrics Summary ---");
                    Console.WriteLine($"  Total Runs    : {summary.TotalRuns} (Success: {summary.SuccessCount}, Rejected/Failed: {summary.RejectedOrFailedCount})");
                    Console.WriteLine($"  Avg Timings   : Total {summary.AvgTotalMs / 1000.0:F2}s | Extract {summary.AvgExtractMs / 1000.0:F2}s | Validate {summary.AvgValidateMs / 1000.0:F2}s | Tailor {summary.AvgTailorMs / 1000.0:F2}s | PDF+DB {summary.AvgRenderAndSaveMs / 1000.0:F2}s");
                    Console.WriteLine($"  Max Total     : {summary.MaxTotalMs / 1000.0:F2}s");
                    if (summary.ErrorBreakdown.Count > 0)
                    {
                        Console.WriteLine($"  Error Breakdown: {string.Join(", ", summary.ErrorBreakdown.Select(kv => $"{kv.Key}={kv.Value}"))}");
                    }
                    if (recent.Count > 0)
                    {
                        Console.WriteLine("\n  Recent Runs:");
                        foreach (var m in recent)
                        {
                            string outcome = m.Success ? $"OK (#{m.ApplicationId})" : $"ERR ({m.ErrorCode ?? "FAIL"})";
                            Console.WriteLine($"    #{m.Id} | {outcome} | {m.Company ?? "N/A"} - {m.Position ?? "N/A"} | Total: {m.TotalMs / 1000.0:F2}s (E:{m.ExtractMs / 1000.0:F1}s V:{m.ValidateMs / 1000.0:F1}s T:{m.TailorMs / 1000.0:F1}s)");
                        }
                    }
                    continue;
                }

                if (input.Equals("/list", StringComparison.OrdinalIgnoreCase))
                {
                    var apps = db.GetApplications();
                    Console.WriteLine($"\n--- Recorded Job Applications ({apps.Count}) ---");
                    foreach (var a in apps)
                    {
                        Console.WriteLine($"#{a.Id} | {a.DateGenerated} | {a.Company} | {a.Position} | Status: {a.Status}");
                        Console.WriteLine($"     CV: {a.CvFileName} | CL: {a.CoverLetterFileName}");
                        Console.WriteLine($"     Folder: {a.FolderDirectory}");
                    }
                    continue;
                }

                if (input.StartsWith("/status ", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && int.TryParse(parts[1], out int appId))
                    {
                        string newStatus = string.Join(" ", parts.Skip(2)).Trim('\"', '\'');
                        bool updated = db.UpdateStatus(appId, newStatus);
                        Console.WriteLine(updated ? $"Updated application #{appId} status to '{newStatus}'." : $"Application #{appId} not found.");
                    }
                    else
                    {
                        Console.WriteLine("Usage: /status <id> <Applied|Sent|Interviewing|Rejected|Rejected/don't reach>");
                    }
                    continue;
                }

                if (input.StartsWith("/delete ", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int appId))
                    {
                        var deleted = db.DeleteApplication(appId);
                        Console.WriteLine(deleted != null
                            ? $"Deleted application #{deleted.Id} ({deleted.Company} - {deleted.Position})."
                            : $"Application #{appId} not found.");
                    }
                    else
                    {
                        Console.WriteLine("Usage: /delete <id>");
                    }
                    continue;
                }

                if (input.StartsWith("/jd ", StringComparison.OrdinalIgnoreCase))
                {
                    string jdArg = input.Substring(4).Trim().Trim('\"', '\'');
                    if (string.IsNullOrWhiteSpace(jdArg))
                    {
                        Console.WriteLine("Usage: /jd <file_path_or_job_description_text>");
                        continue;
                    }

                    var res = (File.Exists(jdArg) || File.Exists(Path.Combine(config.WorkDirectory, jdArg)))
                        ? await processor.ProcessJobFileAsync(jdArg)
                        : await processor.ProcessJobDescriptionAsync(jdArg);
                    PrintResultSummary(res);
                    continue;
                }

                // If user entered an exact path to an existing file in the workspace, process it as a JD file
                string candidateFilePath = input.Trim('\"', '\'');
                if (File.Exists(candidateFilePath) || File.Exists(Path.Combine(config.WorkDirectory, candidateFilePath)))
                {
                    var res = await processor.ProcessJobFileAsync(candidateFilePath);
                    PrintResultSummary(res);
                    continue;
                }

                // Pass all other input directly to Gemini
                try
                {
                    string reply = await chatService.SendMessageAsync(input);
                    Console.ForegroundColor = ConsoleColor.White;
                    Console.WriteLine($"\n{reply}");
                    Console.ResetColor();
                }
                catch (Exception ex)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"\n[Gemini Error] {ex.Message}");
                    Console.ResetColor();
                }
            }
        }

        private static void PrintBanner()
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine(@"
╔══════════════════════════════════════════════════════════════════════════════╗
║                    AI Job Hunting Console Agent (.NET 9)                     ║
║           LinkedIn & Job Portal Processor • CV & Cover Letter Tailor         ║
╚══════════════════════════════════════════════════════════════════════════════╝");
            Console.ResetColor();
        }

        private static int ResolvePort(string[] args, int defaultPort)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--port" || args[i] == "-p") && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsed) && parsed > 0 && parsed <= 65535)
                {
                    return parsed;
                }
            }
            return defaultPort;
        }

        private static System.Collections.Generic.List<string> ExtractPositionalArgs(string[] args)
        {
            var result = new System.Collections.Generic.List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--dir" || args[i] == "-d" || args[i] == "-w" || args[i] == "--port" || args[i] == "-p") && i + 1 < args.Length)
                {
                    i++; // Skip option value
                    continue;
                }
                result.Add(args[i]);
            }
            return result;
        }

        private static void PrintProfileSummary(CandidateProfile profile, ProfileWatcherService watcher)
        {
            Console.WriteLine("\n--- Active Candidate Profile ---");
            Console.WriteLine($"  Source File   : {(watcher.CurrentProfilePath != null ? Path.GetFileName(watcher.CurrentProfilePath) : profile.MasterCvPath ?? "Learned from workspace")}");
            Console.WriteLine($"  Version       : {profile.ProfileVersion ?? "N/A"}{(string.IsNullOrWhiteSpace(profile.SchemaVersion) ? "" : $" (schema {profile.SchemaVersion})")}");
            Console.WriteLine($"  Watching Dir  : {watcher.WatchDirectory} ({(watcher.IsWatching ? "Active" : "Inactive")})");
            Console.WriteLine($"  Name          : {profile.FullName}");
            Console.WriteLine($"  Email         : {profile.Email}");
            Console.WriteLine($"  Phone         : {profile.Phone}");
            Console.WriteLine($"  Location      : {profile.Location}");
            Console.WriteLine($"  Languages     : {string.Join(", ", profile.Languages)}");
            Console.WriteLine($"  Roles         : {profile.Experience.Count}");
            Console.WriteLine($"  Skills        : {profile.CoreSkills.Count} ({string.Join(", ", profile.CoreSkills.Take(10))}...)");
        }

        private static void PrintHelp()
        {
            Console.WriteLine(@"
Interactive Mode:
  Type any question or instruction to chat directly with Gemini (e.g. 'what is profile file do you use?')

Slash Commands:
  /exit                             - Gracefully stop watcher, server, and exit
  /help                             - Show this help menu
  /profile                          - Show active profile JSON, version, and watched folder status
  /scan                             - Re-check latest profile JSON (or re-scan Master CV & templates)
  /list                             - List all applications stored in SQLite database
  /metrics                          - Show processing throughput metrics & recent run timings
  /status <id> <new_status>         - Update status (Applied, Sent, Interviewing, Rejected, Rejected/don't reach)
  /delete <id>                      - Delete an application record from SQLite database
  /jd <file_path_or_text>           - Process a job description file or raw JD text
  /clear                            - Clear Gemini conversation history

REST API (Chrome Extension Integration):
  POST http://localhost:5005/api/job-description   - Post JD JSON { ""content"": ""..."" } or text
  GET  http://localhost:5005/api/applications      - List applications
  GET  http://localhost:5005/api/metrics           - Throughput metrics & per-stage timings
  GET  http://localhost:5005/api/status            - Server, watcher & active profile status
");
        }

        private static string SanitizeExportFileName(string name)
        {
            string invalid = new string(Path.GetInvalidFileNameChars()) + " /\\:*?\"<>|";
            foreach (char c in invalid)
            {
                name = name.Replace(c, '_');
            }
            return System.Text.RegularExpressions.Regex.Replace(name, @"_+", "_").Trim('_');
        }

        private static IResult BuildJobProcessingHttpResult(JobProcessingResult result)
        {
            if (result.Success)
            {
                return Results.Ok(new
                {
                    success = true,
                    applicationId = result.ApplicationId,
                    company = result.Company,
                    position = result.Position,
                    location = result.Location,
                    recruiter = result.Recruiter,
                    dateGenerated = result.DateGenerated,
                    folder = result.FolderDirectory,
                    cvPdf = result.CvPdfPath,
                    coverLetterPdf = result.CoverLetterPdfPath,
                    cvFileName = result.CvFileName,
                    coverLetterFileName = result.CoverLetterFileName,
                    status = result.Status,
                    submissionDateTime = result.SubmissionDateTime,
                    processingTimeMs = result.ProcessingTimeMs
                });
            }

            var payload = new
            {
                success = false,
                errorCode = result.ErrorCode ?? "PROCESSING_ERROR",
                error = result.ErrorMessage ?? "Job processing failed.",
                isDuplicate = result.IsDuplicate,
                isClosed = result.IsClosed,
                existingRecordId = result.ExistingRecordId,
                company = string.IsNullOrWhiteSpace(result.Company) ? null : result.Company,
                position = string.IsNullOrWhiteSpace(result.Position) ? null : result.Position,
                location = result.Location,
                missingFields = result.MissingFields,
                restrictionViolations = result.RestrictionViolations,
                missingRequirements = result.MissingRequirements,
                processingTimeMs = result.ProcessingTimeMs
            };

            if (result.IsDuplicate)
            {
                return Results.Conflict(payload);
            }

            if (result.IsClosed
                || (result.RestrictionViolations != null && result.RestrictionViolations.Any())
                || (result.MissingRequirements != null && result.MissingRequirements.Any()))
            {
                return Results.UnprocessableEntity(payload);
            }

            return Results.BadRequest(payload);
        }

        private static void PrintResultSummary(JobProcessingResult res)
        {
            Console.WriteLine();
            if (res.Success)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("===============================================================================");
                Console.WriteLine($"[SUCCESS] Tailored Application Created for: {res.Company} - {res.Position}");
                Console.WriteLine("===============================================================================");
                Console.WriteLine($"  Application ID : #{res.ApplicationId}");
                Console.WriteLine($"  Company        : {res.Company}");
                Console.WriteLine($"  Position       : {res.Position}");
                Console.WriteLine($"  Location       : {res.Location ?? "N/A"}");
                Console.WriteLine($"  Recruiter      : {res.Recruiter ?? "N/A"}");
                Console.WriteLine($"  Date Generated : {res.DateGenerated}");
                Console.WriteLine($"  Status         : {res.Status}");
                Console.WriteLine($"  Folder         : {res.FolderDirectory}");
                Console.WriteLine($"  CV PDF         : {res.CvPdfPath}");
                Console.WriteLine($"  Cover Letter   : {res.CoverLetterPdfPath}");
                Console.WriteLine("===============================================================================");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("===============================================================================");
                Console.WriteLine($"[ERROR] Job Processing Rejected{(string.IsNullOrWhiteSpace(res.ErrorCode) ? "" : $" ({res.ErrorCode})")}");
                Console.WriteLine("===============================================================================");
                if (!string.IsNullOrWhiteSpace(res.Company) || !string.IsNullOrWhiteSpace(res.Position))
                {
                    Console.WriteLine($"  Target Role    : {res.Company} - {res.Position}{(string.IsNullOrWhiteSpace(res.Location) ? "" : $" ({res.Location})")}");
                }
                Console.WriteLine($"  Reason         : {res.ErrorMessage}");
                if (res.IsDuplicate)
                {
                    Console.WriteLine($"  Duplicate Blame: Job for '{res.Company}' - '{res.Position}' already exists in DB (ID: {res.ExistingRecordId})");
                }
                if (res.MissingFields != null && res.MissingFields.Any())
                {
                    Console.WriteLine($"  Missing Fields : {string.Join(", ", res.MissingFields)}");
                }
                if (res.RestrictionViolations != null && res.RestrictionViolations.Any())
                {
                    Console.WriteLine("  Restriction Violations:");
                    foreach (var v in res.RestrictionViolations)
                    {
                        Console.WriteLine($"    - [{v.Category}] {v.Rule}: {v.Detail}");
                    }
                }
                if (res.MissingRequirements != null && res.MissingRequirements.Any())
                {
                    Console.WriteLine("  Missing Required Skills / Requirements:");
                    foreach (var m in res.MissingRequirements)
                    {
                        Console.WriteLine($"    - [{m.Type}] {m.Item}: {m.Detail}");
                    }
                }
                Console.WriteLine("===============================================================================");
                Console.ResetColor();
            }
        }
    }
}
