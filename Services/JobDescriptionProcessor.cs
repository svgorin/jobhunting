using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI;
using Google.GenAI.Types;
using JobHuntingAgent.Configuration;
using JobHuntingAgent.Database;

namespace JobHuntingAgent.Services
{
    public class RestrictionViolation
    {
        public string Category { get; set; } = string.Empty; // workplace_language, location_and_commute, legal_non_compete, other_restriction
        public string Rule { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
    }

    public class MissingRequirement
    {
        public string Type { get; set; } = string.Empty; // skill, language, tool, framework, experience, credential
        public string Item { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
    }

    public class ProfileValidationResult
    {
        public bool Passed { get; set; } = true;
        public List<RestrictionViolation> RestrictionViolations { get; set; } = new();
        public List<MissingRequirement> MissingRequirements { get; set; } = new();
    }

    public class JobProcessingResult
    {
        public bool Success { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public List<string>? MissingFields { get; set; }
        public List<RestrictionViolation>? RestrictionViolations { get; set; }
        public List<MissingRequirement>? MissingRequirements { get; set; }
        public bool IsDuplicate { get; set; }
        public bool IsClosed { get; set; }
        public int? ExistingRecordId { get; set; }

        public int ApplicationId { get; set; }
        public string Company { get; set; } = string.Empty;
        public string Position { get; set; } = string.Empty;
        public string? Location { get; set; }
        public string? Recruiter { get; set; }
        public string DateGenerated { get; set; } = string.Empty;
        public string FolderDirectory { get; set; } = string.Empty;
        public string CvPdfPath { get; set; } = string.Empty;
        public string CoverLetterPdfPath { get; set; } = string.Empty;
        public string CvFileName { get; set; } = string.Empty;
        public string CoverLetterFileName { get; set; } = string.Empty;
        public string Status { get; set; } = "Applied";
        public string SubmissionDateTime { get; set; } = string.Empty;
        public long ProcessingTimeMs { get; set; }
    }

    public class ExtractedJobDetails
    {
        public string? Company { get; set; }
        public string? Position { get; set; }
        public string? Location { get; set; }
        public string? Recruiter { get; set; }
        public List<string> KeyRequirements { get; set; } = new();
        public List<string> TechStack { get; set; } = new();
        public string? CompanyMission { get; set; }
        public string? CleanedJobDescription { get; set; }
    }

    public class TailoredGenerationResponse
    {
        public TailoredCvModel Cv { get; set; } = new();
        public TailoredCoverLetterModel CoverLetter { get; set; } = new();
    }

    public class JobDescriptionProcessor
    {
        private readonly GeminiConfig _config;
        private readonly JobApplicationDb _db;
        private readonly WorkspaceLearner _learner;
        private readonly string _workDir;
        private readonly Client? _geminiClient;

        private static readonly TimeSpan GeminiCallTimeout = TimeSpan.FromSeconds(45);
        private static readonly HashSet<string> ValidationProfileKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "identity",
            "languages",
            "education",
            "certifications_and_standards",
            "constraints_and_preferences",
            "verified_skills",
            "experience_bricks",
            "validation_protocol"
        };

        private static readonly Regex[] ClosedJobPatterns = new[]
        {
            new Regex(@"\bno\s+longer\s+accepting\s+(?:applications|applicants|resumes|candidates)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"\bnot\s+(?:currently\s+)?accepting\s+(?:new\s+)?(?:applications|applicants|resumes|candidates)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"\b(?:this\s+)?(?:job\s+posting|job|position|role|posting|opening|vacancy|requisition)\s+(?:is\s+no\s+longer\s+available|has\s+expired|is\s+(?:now\s+)?closed|has\s+been\s+closed|has\s+been\s+filled|is\s+filled)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"\bapplications?\s+(?:are|have)\s+(?:now\s+)?closed\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"\bapplication\s+(?:window|period)\s+(?:is|has)\s+closed\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"\bapplication\s+deadline\s+has\s+passed\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        };

        public static string? DetectClosedJobPosting(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            foreach (var pattern in ClosedJobPatterns)
            {
                var match = pattern.Match(text);
                if (match.Success)
                {
                    return Regex.Replace(match.Value, @"\s+", " ").Trim();
                }
            }

            return null;
        }

        public JobDescriptionProcessor(GeminiConfig config, JobApplicationDb db, WorkspaceLearner learner, string? workDir = null)
        {
            _config = config;
            _db = db;
            _learner = learner;
            _workDir = Path.GetFullPath(workDir ?? Directory.GetCurrentDirectory());
            _geminiClient = !string.IsNullOrWhiteSpace(config.ApiKey)
                ? new Client(apiKey: config.ApiKey)
                : null;
        }

        public async Task<JobProcessingResult> ProcessJobFileAsync(string filePath, CancellationToken cancellationToken = default)
        {
            string fullPath = Path.IsPathRooted(filePath) ? filePath : Path.Combine(_workDir, filePath);
            if (!System.IO.File.Exists(fullPath))
            {
                return new JobProcessingResult
                {
                    Success = false,
                    ErrorCode = "FILE_NOT_FOUND",
                    ErrorMessage = $"Job description file not found: {filePath}"
                };
            }

            string rawContent = DocumentReaders.ReadDocumentText(fullPath);
            return await ProcessJobDescriptionAsync(rawContent, Path.GetFileName(filePath), cancellationToken);
        }

        public async Task<JobProcessingResult> ProcessJobDescriptionAsync(string rawContent, string? sourceIdentifier = null, CancellationToken cancellationToken = default)
        {
            var totalSw = Stopwatch.StartNew();

            if (string.IsNullOrWhiteSpace(rawContent))
            {
                return new JobProcessingResult
                {
                    Success = false,
                    ErrorCode = "EMPTY_CONTENT",
                    ErrorMessage = "Job description content is empty.",
                    MissingFields = new List<string> { "company", "position", "content" },
                    ProcessingTimeMs = totalSw.ElapsedMilliseconds
                };
            }

            // Clean raw HTML tags if HTML was submitted
            string rawCleanedText = rawContent.Contains("<") && rawContent.Contains(">")
                ? DocumentReaders.ReadCleanHtml(rawContent)
                : rawContent.Trim();

            // Step 0: Reject closed / expired job postings immediately before calling Gemini
            string? closedIndicator = DetectClosedJobPosting(rawCleanedText);
            if (!string.IsNullOrWhiteSpace(closedIndicator))
            {
                var hint = ExtractHeuristic(rawCleanedText);
                string closedMsg = $"Job posting is closed and cannot be applied to (detected: \"{closedIndicator}\").";
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[Processor] REJECTED (JOB_CLOSED): {closedMsg}");
                Console.ResetColor();

                var closedResult = new JobProcessingResult
                {
                    Success = false,
                    ErrorCode = "JOB_CLOSED",
                    IsClosed = true,
                    ErrorMessage = closedMsg,
                    Company = hint.Company ?? string.Empty,
                    Position = hint.Position ?? string.Empty,
                    Location = hint.Location,
                    ProcessingTimeMs = totalSw.ElapsedMilliseconds
                };
                TryRecordMetric(closedResult, sourceIdentifier, rawCleanedText.Length, 0, 0, 0, 0, totalSw.ElapsedMilliseconds);
                return closedResult;
            }

            // Step 1: Ensure candidate profile is learned
            var candidateProfile = await _learner.LearnFromWorkspaceAsync();

            // Step 2: Extract structured fields & brush out webpage noise with Gemini
            Console.WriteLine("[Processor] Extracting job fields & brushing out page noise with Gemini...");
            var stageSw = Stopwatch.StartNew();
            var extracted = await ExtractJobDetailsAsync(rawCleanedText, cancellationToken);
            long extractMs = stageSw.ElapsedMilliseconds;

            // Step 3: Validate required fields
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(extracted.Company)) missing.Add("company name");
            if (string.IsNullOrWhiteSpace(extracted.Position)) missing.Add("position title");

            if (missing.Any())
            {
                string errMsg = $"Required fields could not be extracted from job description. Missing: [{string.Join(", ", missing)}].";
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[Processor] Validation Error: {errMsg}");
                Console.ResetColor();

                var missingResult = new JobProcessingResult
                {
                    Success = false,
                    ErrorCode = "MISSING_JD_FIELDS",
                    ErrorMessage = errMsg,
                    MissingFields = missing,
                    ProcessingTimeMs = totalSw.ElapsedMilliseconds
                };
                TryRecordMetric(missingResult, sourceIdentifier, rawCleanedText.Length, extractMs, 0, 0, 0, totalSw.ElapsedMilliseconds);
                return missingResult;
            }

            string company = extracted.Company!.Trim();
            string position = extracted.Position!.Trim();

            // Build clean canonical JD strictly limited to Position Title, Company, (Location), and Job Description per se
            string jdBody = !string.IsNullOrWhiteSpace(extracted.CleanedJobDescription)
                ? extracted.CleanedJobDescription.Trim()
                : rawCleanedText;
            string cleanedText = FormatCanonicalJobDescription(position, company, extracted.Location, jdBody);

            // Compute hash on the noise-brushed JD for reliable duplicate detection
            string jobHash = ComputeContentHash(cleanedText);

            // Step 4a: Check if company is marked "Rejected/don't reach"
            var (isDoNotReach, blockedRecord) = _db.CheckCompanyDoNotReach(company);
            if (isDoNotReach && blockedRecord != null)
            {
                string blockDetail = $"Company '{company}' is marked as '{blockedRecord.Status}' (Record #{blockedRecord.Id}: {blockedRecord.Position}, {blockedRecord.DateGenerated}). Do not generate a CV or reach out to this company.";
                string blockMsg = $"WARNING: Company '{company}' has status '{blockedRecord.Status}' (Record #{blockedRecord.Id} — {blockedRecord.Position}, {blockedRecord.DateGenerated}). CV generation blocked.";
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[Processor] Blocked (COMPANY_REJECTED_DO_NOT_REACH): {blockMsg}");
                Console.ResetColor();

                var blockedResult = new JobProcessingResult
                {
                    Success = false,
                    ErrorCode = "COMPANY_REJECTED_DO_NOT_REACH",
                    ErrorMessage = blockMsg,
                    ExistingRecordId = blockedRecord.Id,
                    Company = company,
                    Position = position,
                    Location = extracted.Location,
                    Recruiter = extracted.Recruiter,
                    ProcessingTimeMs = totalSw.ElapsedMilliseconds,
                    RestrictionViolations = new List<RestrictionViolation>
                    {
                        new RestrictionViolation
                        {
                            Category = "company_do_not_reach",
                            Rule = JobApplicationDb.StatusRejectedDoNotReach,
                            Detail = blockDetail
                        }
                    }
                };
                TryRecordMetric(blockedResult, sourceIdentifier, rawCleanedText.Length, extractMs, 0, 0, 0, totalSw.ElapsedMilliseconds);
                return blockedResult;
            }

            // Step 4b: Duplicate detection
            var (isDuplicate, existingRecord) = _db.CheckDuplicate(jobHash, company, position);
            if (isDuplicate && existingRecord != null)
            {
                string dupMsg = $"Duplicate job description detected! A job for '{company}' - '{position}' was already processed on {existingRecord.DateGenerated} (ID: {existingRecord.Id}).";
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[Processor] Duplicate Blame: {dupMsg}");
                Console.ResetColor();

                var dupResult = new JobProcessingResult
                {
                    Success = false,
                    ErrorCode = "DUPLICATE_APPLICATION",
                    IsDuplicate = true,
                    ErrorMessage = dupMsg,
                    ExistingRecordId = existingRecord.Id,
                    Company = company,
                    Position = position,
                    Location = extracted.Location,
                    ProcessingTimeMs = totalSw.ElapsedMilliseconds
                };
                TryRecordMetric(dupResult, sourceIdentifier, rawCleanedText.Length, extractMs, 0, 0, 0, totalSw.ElapsedMilliseconds);
                return dupResult;
            }

            // Step 4c: Fast local deterministic restriction pre-check before calling Gemini validation
            var localValidation = ValidateHeuristic(candidateProfile, extracted, cleanedText);
            if (!localValidation.Passed && (localValidation.RestrictionViolations.Any() || localValidation.MissingRequirements.Any()))
            {
                var localRejected = BuildValidationRejectionResult(localValidation, company, position, extracted, extractMs, 0, totalSw.ElapsedMilliseconds);
                TryRecordMetric(localRejected, sourceIdentifier, rawCleanedText.Length, extractMs, 0, 0, 0, totalSw.ElapsedMilliseconds);
                return localRejected;
            }

            Console.WriteLine($"[Processor] Processing JD for: {company} | {position} | Location: {extracted.Location ?? "N/A"} | Recruiter: {extracted.Recruiter ?? "N/A"}");

            // Step 4.5: Hard Restriction & Required Skill Gap Validation Gate (per active profile JSON)
            Console.WriteLine("[Processor] Checking profile hard restrictions & required skills...");
            stageSw.Restart();
            var validation = await ValidateJobAgainstProfileAsync(candidateProfile, extracted, cleanedText, cancellationToken);
            long validateMs = stageSw.ElapsedMilliseconds;
            bool hasViolations = validation.RestrictionViolations.Any();
            bool hasMissingReqs = validation.MissingRequirements.Any();
            if (!validation.Passed || hasViolations || hasMissingReqs)
            {
                var rejected = BuildValidationRejectionResult(validation, company, position, extracted, extractMs, validateMs, totalSw.ElapsedMilliseconds);
                TryRecordMetric(rejected, sourceIdentifier, rawCleanedText.Length, extractMs, validateMs, 0, 0, totalSw.ElapsedMilliseconds);
                return rejected;
            }

            // Step 5: Tailor CV and Cover Letter in natural manner
            Console.WriteLine("[Processor] Generating tailored CV and Cover Letter...");
            stageSw.Restart();
            var tailored = await TailorDocumentsAsync(candidateProfile, extracted, cleanedText, cancellationToken);
            long tailorMs = stageSw.ElapsedMilliseconds;

            // Step 6: Create target folder: {Company}_{Position}_{date dd-mm-yyyy}
            stageSw.Restart();
            string dateStr = DateTime.Now.ToString("dd-MM-yyyy");
            string safeCompany = SanitizeFileName(company);
            string safePosition = SanitizeFileName(position);
            string folderName = $"{safeCompany}_{safePosition}_{dateStr}";
            string folderPath = Path.Combine(_workDir, folderName);

            Directory.CreateDirectory(folderPath);

            // File names
            string cvPdfName = $"CV_{safeCompany}_{safePosition}.pdf";
            string coverLetterPdfName = $"CoverLetter_{safeCompany}_{safePosition}.pdf";
            string cvPdfPath = Path.Combine(folderPath, cvPdfName);
            string coverLetterPdfPath = Path.Combine(folderPath, coverLetterPdfName);

            string cvMdPath = Path.Combine(folderPath, $"CV_{safeCompany}_{safePosition}.md");
            string coverLetterMdPath = Path.Combine(folderPath, $"CoverLetter_{safeCompany}_{safePosition}.md");
            string jdDumpPath = Path.Combine(folderPath, "JobDescription.txt");

            // Save text/markdown artifacts
            await System.IO.File.WriteAllTextAsync(jdDumpPath, cleanedText);
            await System.IO.File.WriteAllTextAsync(cvMdPath, FormatCvAsMarkdown(tailored.Cv));
            await System.IO.File.WriteAllTextAsync(coverLetterMdPath, FormatCoverLetterAsMarkdown(tailored.CoverLetter));

            // Generate PDFs
            Console.WriteLine($"[Processor] Rendering PDFs to: {folderPath}");
            PdfGenerator.GenerateCvPdf(tailored.Cv, cvPdfPath);
            PdfGenerator.GenerateCoverLetterPdf(tailored.CoverLetter, coverLetterPdfPath);

            // Compress PDFs before storing as binary BLOBs in SQLite
            byte[] rawCvBytes = await System.IO.File.ReadAllBytesAsync(cvPdfPath);
            byte[] rawClBytes = await System.IO.File.ReadAllBytesAsync(coverLetterPdfPath);
            byte[] compressedCvBytes = PdfCompression.Compress(rawCvBytes);
            byte[] compressedClBytes = PdfCompression.Compress(rawClBytes);

            // Step 7: Record in SQLite DB (with compressed binary CV and Cover Letter PDFs)
            string nowIso = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            var record = new JobApplicationRecord
            {
                JobHash = jobHash,
                Company = company,
                Position = position,
                Location = extracted.Location,
                Recruiter = extracted.Recruiter,
                DateGenerated = dateStr,
                CvFileName = cvPdfName,
                CvPath = cvPdfPath,
                Cv = compressedCvBytes,
                CoverLetterFileName = coverLetterPdfName,
                CoverLetterPath = coverLetterPdfPath,
                CoverLetter = compressedClBytes,
                FolderDirectory = folderPath,
                Status = "Applied",
                SubmissionDateTime = nowIso,
                JobDescription = cleanedText,
                JobDescriptionPath = jdDumpPath,
                SourceUrl = !string.IsNullOrWhiteSpace(sourceIdentifier)
                            && (sourceIdentifier.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                || sourceIdentifier.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    ? sourceIdentifier
                    : null,
                RawJobDescription = null,
                CreatedAt = nowIso
            };

            int appId = _db.SaveApplication(record);
            long renderAndSaveMs = stageSw.ElapsedMilliseconds;
            long totalMs = totalSw.ElapsedMilliseconds;
            int rawJdBytes = Encoding.UTF8.GetByteCount(cleanedText);

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[Processor] Successfully created application record #{appId}!");
            Console.WriteLine($"  - Folder: {folderPath}");
            Console.WriteLine($"  - JD: JobDescription.txt (DB binary: {rawJdBytes:N0} -> {record.JobDescriptionCompressedBytes:N0} bytes)");
            Console.WriteLine($"  - CV: {cvPdfName} (DB binary: {rawCvBytes.Length:N0} -> {compressedCvBytes.Length:N0} bytes)");
            Console.WriteLine($"  - Cover Letter: {coverLetterPdfName} (DB binary: {rawClBytes.Length:N0} -> {compressedClBytes.Length:N0} bytes)");
            Console.WriteLine($"[Processor] Timing -> Extract: {extractMs / 1000.0:F2}s | Validate: {validateMs / 1000.0:F2}s | Tailor: {tailorMs / 1000.0:F2}s | PDF+DB: {renderAndSaveMs / 1000.0:F2}s | Total: {totalMs / 1000.0:F2}s");
            Console.ResetColor();

            var successResult = new JobProcessingResult
            {
                Success = true,
                ApplicationId = appId,
                Company = company,
                Position = position,
                Location = extracted.Location,
                Recruiter = extracted.Recruiter,
                DateGenerated = dateStr,
                FolderDirectory = folderPath,
                CvPdfPath = cvPdfPath,
                CoverLetterPdfPath = coverLetterPdfPath,
                CvFileName = cvPdfName,
                CoverLetterFileName = coverLetterPdfName,
                Status = "Applied",
                SubmissionDateTime = nowIso,
                ProcessingTimeMs = totalMs
            };

            TryRecordMetric(
                successResult,
                sourceIdentifier,
                rawCleanedText.Length,
                extractMs,
                validateMs,
                tailorMs,
                renderAndSaveMs,
                totalMs,
                rawJdBytes,
                record.JobDescriptionCompressedBytes,
                rawCvBytes.Length,
                compressedCvBytes.Length,
                rawClBytes.Length,
                compressedClBytes.Length);

            return successResult;
        }

        private void TryRecordMetric(
            JobProcessingResult result,
            string? sourceIdentifier,
            int inputChars,
            long extractMs,
            long validateMs,
            long tailorMs,
            long renderAndSaveMs,
            long totalMs,
            int jdRawBytes = 0,
            int jdCompressedBytes = 0,
            int cvRawBytes = 0,
            int cvCompressedBytes = 0,
            int clRawBytes = 0,
            int clCompressedBytes = 0)
        {
            try
            {
                _db.SaveMetric(new ProcessingMetricRecord
                {
                    ApplicationId = result.Success ? result.ApplicationId : result.ExistingRecordId,
                    Timestamp = DateTime.UtcNow.ToString("o"),
                    Source = string.IsNullOrWhiteSpace(sourceIdentifier) ? "text" : sourceIdentifier,
                    Company = string.IsNullOrWhiteSpace(result.Company) ? null : result.Company,
                    Position = string.IsNullOrWhiteSpace(result.Position) ? null : result.Position,
                    Success = result.Success,
                    ErrorCode = result.ErrorCode,
                    ModelName = _config.ModelName,
                    InputChars = inputChars,
                    ExtractMs = extractMs,
                    ValidateMs = validateMs,
                    TailorMs = tailorMs,
                    RenderAndSaveMs = renderAndSaveMs,
                    TotalMs = totalMs,
                    JdRawBytes = jdRawBytes,
                    JdCompressedBytes = jdCompressedBytes,
                    CvRawBytes = cvRawBytes,
                    CvCompressedBytes = cvCompressedBytes,
                    CoverLetterRawBytes = clRawBytes,
                    CoverLetterCompressedBytes = clCompressedBytes
                });
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[Metrics] Warning: failed to persist metric: {ex.Message}");
                Console.ResetColor();
            }
        }

        private static JobProcessingResult BuildValidationRejectionResult(
            ProfileValidationResult validation,
            string company,
            string position,
            ExtractedJobDetails extracted,
            long extractMs,
            long validateMs,
            long totalMs)
        {
            bool hasViolations = validation.RestrictionViolations.Any();
            bool hasMissingReqs = validation.MissingRequirements.Any();
            string errorCode = (hasViolations && hasMissingReqs)
                ? "PROFILE_VALIDATION_FAILED"
                : (hasViolations ? "RESTRICTION_VIOLATION" : "MISSING_REQUIRED_SKILLS");

            var errorParts = new List<string>();
            foreach (var v in validation.RestrictionViolations)
            {
                string ruleLabel = !string.IsNullOrWhiteSpace(v.Rule) ? v.Rule : v.Category;
                errorParts.Add($"ERROR: Confirmed restriction violated ({ruleLabel}) — {v.Detail}");
            }
            foreach (var m in validation.MissingRequirements)
            {
                string reqType = !string.IsNullOrWhiteSpace(m.Type) ? m.Type : "skill";
                errorParts.Add($"ERROR: Required {reqType} \"{m.Item}\" is required by the JD but missing in the stored profile. {m.Detail}".Trim());
            }

            string combinedError = errorParts.Any()
                ? string.Join(" | ", errorParts)
                : "Job description failed candidate profile restriction/requirement validation.";

            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[Processor] REJECTED ({errorCode}): {combinedError}");
            Console.WriteLine($"[Processor] Timing -> Extract: {extractMs / 1000.0:F2}s | Validate: {validateMs / 1000.0:F2}s | Total: {totalMs / 1000.0:F2}s");
            Console.ResetColor();

            return new JobProcessingResult
            {
                Success = false,
                ErrorCode = errorCode,
                ErrorMessage = combinedError,
                Company = company,
                Position = position,
                Location = extracted.Location,
                Recruiter = extracted.Recruiter,
                RestrictionViolations = hasViolations ? validation.RestrictionViolations : null,
                MissingRequirements = hasMissingReqs ? validation.MissingRequirements : null,
                ProcessingTimeMs = totalMs
            };
        }

        private async Task<string> GenerateJsonWithTimeoutAsync(
            string prompt,
            float temperature,
            TimeSpan timeout,
            CancellationToken callerCt)
        {
            if (_geminiClient == null)
                throw new InvalidOperationException("Gemini API client is not initialized.");

            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerCt, timeoutCts.Token);

            var config = new GenerateContentConfig
            {
                Temperature = temperature,
                ResponseMimeType = "application/json",
                ThinkingConfig = new ThinkingConfig { ThinkingBudget = 0 }
            };

            var response = await _geminiClient.Models.GenerateContentAsync(
                model: _config.ModelName,
                contents: prompt,
                config: config,
                cancellationToken: linkedCts.Token
            );

            return response.Text ?? string.Empty;
        }

        private static string BuildValidationProfileJson(CandidateProfile profile)
        {
            if (string.IsNullOrWhiteSpace(profile.RawProfileJson))
            {
                return JsonSerializer.Serialize(profile);
            }

            try
            {
                using var doc = JsonDocument.Parse(profile.RawProfileJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return profile.RawProfileJson;

                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
                {
                    writer.WriteStartObject();
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (ValidationProfileKeys.Contains(prop.Name))
                        {
                            prop.WriteTo(writer);
                        }
                    }
                    writer.WriteEndObject();
                }

                return Encoding.UTF8.GetString(stream.ToArray());
            }
            catch
            {
                return BuildMinifiedProfileJson(profile);
            }
        }

        private static string BuildMinifiedProfileJson(CandidateProfile profile)
        {
            if (string.IsNullOrWhiteSpace(profile.RawProfileJson))
            {
                return JsonSerializer.Serialize(profile);
            }

            try
            {
                using var doc = JsonDocument.Parse(profile.RawProfileJson);
                return JsonSerializer.Serialize(doc.RootElement);
            }
            catch
            {
                return profile.RawProfileJson;
            }
        }

        private async Task<ExtractedJobDetails> ExtractJobDetailsAsync(string jdText, CancellationToken cancellationToken = default)
        {
            if (_geminiClient == null)
            {
                // Fallback heuristic extraction
                return ExtractHeuristic(jdText);
            }

            string inputText = jdText.Length > 15000 ? jdText.Substring(0, 15000) : jdText;
            string prompt = $@"
You are extracting a single job posting from raw web page text.
Be very accurate and brush out ALL web page noise.

Identify:
1. Company name (e.g. Houzz, Google, Canonical, etc.)
2. Position title (e.g. Senior Full Stack Software Engineer - Payments)
3. Location & work mode if mentioned (e.g. Israel (Remote), Tel Aviv (Hybrid), New York (On-site))
4. Recruiter or hiring manager name if mentioned (otherwise null)
5. Core technical requirements & tech stack
6. Company mission or domain
7. `cleanedJobDescription`: The job description PER SE for this role ONLY — faithful, clean plain text preserving the real role summary, responsibilities, mandatory & preferred requirements/qualifications, tech stack, language/location/work-mode notes, and benefits.
   STRICTLY REMOVE all web page chrome and noise:
   - Site navigation menus, search bars, login/sign-in prompts, breadcrumbs
   - Action buttons ('Easy Apply', 'Apply now', 'Save', 'Share', 'Show more', 'See more')
   - LinkedIn/portal widgets ('People also viewed', 'Similar jobs', 'Premium insights', 'How you match', 'Try Premium', applicant counts, 'Posted X days ago', 'Actively reviewing applicants')
   - Cookie banners, legal footers, copyright notices, social links, unrelated job cards or ads
   Do NOT invent or drop any real job requirement, restriction, language requirement, or responsibility from the target job description.

Raw Web Page / Job Text:
{inputText}

Respond ONLY with valid JSON matching this schema:
{{
  ""company"": ""..."",
  ""position"": ""..."",
  ""location"": ""..."",
  ""recruiter"": null,
  ""keyRequirements"": [""...""],
  ""techStack"": [""...""],
  ""companyMission"": ""..."",
  ""cleanedJobDescription"": ""...""
}}
If company or position cannot be identified from the text, set them to null.";

            try
            {
                string rawText = await GenerateJsonWithTimeoutAsync(prompt, 0.0f, GeminiCallTimeout, cancellationToken);
                string text = CleanJsonFence(rawText);
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var parsed = JsonSerializer.Deserialize<ExtractedJobDetails>(text, options);
                if (parsed != null && (!string.IsNullOrEmpty(parsed.Company) || !string.IsNullOrEmpty(parsed.Position)))
                {
                    return parsed;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Processor] Gemini extraction warning: {ex.Message}. Falling back to heuristic.");
            }

            return ExtractHeuristic(jdText);
        }

        private async Task<ProfileValidationResult> ValidateJobAgainstProfileAsync(CandidateProfile profile, ExtractedJobDetails jd, string cleanedText, CancellationToken cancellationToken = default)
        {
            if (_geminiClient == null)
            {
                return ValidateHeuristic(profile, jd, cleanedText);
            }

            string profileJson = BuildValidationProfileJson(profile);
            string jdJson = JsonSerializer.Serialize(jd);

            string prompt = $@"
You are a strict, deterministic Job Description compliance auditor.
Evaluate the target Job Description against the Candidate Master Profile JSON (Single Source of Truth).

Today's date: {DateTime.Now:yyyy-MM-dd}

STEP 1 — CONFIRMED HARD RESTRICTIONS (check `constraints_and_preferences.confirmed_hard_restrictions` and `languages`):
- `workplace_language`: If the JD requires, expects, or implies Hebrew proficiency (e.g. 'Hebrew required', 'fluent Hebrew', 'native Hebrew', 'Hebrew speaker', or JD written requiring Hebrew communication) while the profile has `hebrew_required_allowed: false` or Hebrew proficiency 'None', flag a restriction violation with category `workplace_language`.
- `location_and_commute`: Check the JD location and work mode (On-site / Hybrid / Remote) against `location_and_commute.allowed_modes`.
  - ALLOWED: Remote (Global / US / Australia / EMEA), Hybrid/On-site along Tel Aviv Light Rail Red Line (Shalma/Salame to Ramat Gan — e.g. Tel Aviv Red Line / Jaffa / Azrieli / Sarona / Ramat Gan Bursa), OR Relocation to the United States (E-3 Visa eligible).
  - VIOLATION (`location_and_commute`): Any On-site or Hybrid role outside the allowed modes (e.g. On-site/Hybrid in Herzliya, Ra'anana, Haifa, Jerusalem, Netanya, Beer Sheva, Rehovot, Yokneam, Kfar Saba, Hod HaSharon, Airport City, Modi'in, or On-site/Hybrid in non-US countries like UK/EU without remote option).
  - Do NOT flag if the role is Remote or within Tel Aviv Red Line / US Relocation.
- `legal_non_compete`: If today's date is before `legal_non_compete.active_until_date` and the company is a direct ICE competitor in financial pricing/market data/analytics, an ICE IPA institutional client (including major Israeli banks such as Bank Hapoalim, Bank Leumi, Mizrahi-Tefahot, Discount Bank, FIBI), or an ICE IPA subcontractor (including Vector Risk), flag a restriction violation with category `legal_non_compete`.

STEP 2 — MANDATORY JD GAP CHECK (check `verified_skills`, `explicitly_absent_skills_do_not_claim`, `languages`, `certifications_and_standards`, `education`, `experience_bricks`):
- Check every MANDATORY / REQUIRED skill, programming language, framework, tool, cloud technology, spoken language, domain requirement, or certification in the JD.
- ONLY flag items that are genuinely REQUIRED / MUST-HAVE by the JD AND missing from the candidate's profile (pay special attention to `explicitly_absent_skills_do_not_claim` such as Python, Go, Terraform, Next.js, Hebrew, Quantitative Finance Modeling).
- Do NOT flag items listed only under 'Nice to have', 'Advantage', 'Bonus', 'Plus', or 'Preferred'.
- Do NOT flag an item if the JD lists it as an OR-alternative (e.g. 'Experience with C#, Java, or Python') and the candidate has one of the other listed options (e.g. C# or Java).

Candidate Master Profile JSON:
{profileJson}

Extracted JD Metadata:
{jdJson}

Job Description Text:
{(cleanedText.Length > 6000 ? cleanedText.Substring(0, 6000) : cleanedText)}

Respond ONLY with valid JSON matching this exact schema:
{{
  ""passed"": true,
  ""restrictionViolations"": [
    {{
      ""category"": ""location_and_commute"",
      ""rule"": ""Location & Commute Restriction"",
      ""detail"": ""Specific reason citing JD text and profile rule.""
    }}
  ],
  ""missingRequirements"": [
    {{
      ""type"": ""skill"",
      ""item"": ""Python"",
      ""detail"": ""JD requires mandatory Python experience, which is absent from the candidate profile.""
    }}
  ]
}}
Set ""passed"" to false whenever restrictionViolations OR missingRequirements is non-empty. If everything passes, return empty arrays and ""passed"": true.";

            try
            {
                string rawText = await GenerateJsonWithTimeoutAsync(prompt, 0.0f, GeminiCallTimeout, cancellationToken);
                string text = CleanJsonFence(rawText);
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var parsed = JsonSerializer.Deserialize<ProfileValidationResult>(text, options);
                if (parsed != null)
                {
                    parsed.RestrictionViolations ??= new List<RestrictionViolation>();
                    parsed.MissingRequirements ??= new List<MissingRequirement>();
                    parsed.Passed = parsed.Passed
                                    && parsed.RestrictionViolations.Count == 0
                                    && parsed.MissingRequirements.Count == 0;
                    return parsed;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[Processor] Gemini validation warning: {ex.Message}. Running local fallback restriction checks.");
                Console.ResetColor();
            }

            return ValidateHeuristic(profile, jd, cleanedText);
        }

        private static ProfileValidationResult ValidateHeuristic(CandidateProfile profile, ExtractedJobDetails jd, string cleanedText)
        {
            var result = new ProfileValidationResult { Passed = true };
            string combined = $"{jd.Company} {jd.Position} {jd.Location} {cleanedText}";

            // 1. Workplace language: Hebrew required
            if (Regex.IsMatch(combined, @"(?i)(?:hebrew\s+(?:is\s+)?(?:required|mandatory|must|fluent|native)|(?:fluent|native|proficient|strong)\s+(?:in\s+)?hebrew|must\s+speak\s+hebrew)")
                && !Regex.IsMatch(combined, @"(?i)no\s+hebrew\s+(?:is\s+)?required"))
            {
                result.RestrictionViolations.Add(new RestrictionViolation
                {
                    Category = "workplace_language",
                    Rule = "English-Only Workplace",
                    Detail = "Job description requires Hebrew proficiency, which violates confirmed restriction (candidate speaks English and Russian, no Hebrew)."
                });
            }

            // 2. Non-Red-Line on-site/hybrid cities in Israel when not remote
            bool mentionsRemote = Regex.IsMatch(combined, @"(?i)\b(fully\s+remote|100%\s+remote|remote\s*\(|work\s+from\s+home|remote\s+first|global\s+remote)\b");
            if (!mentionsRemote)
            {
                var offRedLineCity = Regex.Match(jd.Location ?? combined, @"(?i)\b(Herzliya|Ra'?anana|Haifa|Jerusalem|Netanya|Beer\s*Sheva|Be'?er\s*Sheva|Yokneam|Rehovot|Modi'?in|Kfar\s*Saba|Hod\s*HaSharon|Airport\s*City|Caesarea|Kiryat\s*Gat)\b");
                bool onsiteOrHybrid = Regex.IsMatch(combined, @"(?i)\b(on-?site|hybrid|in-?office|days\s+(?:a|per)\s+week\s+in\s+(?:the\s+)?office)\b");
                if (offRedLineCity.Success && (onsiteOrHybrid || !string.IsNullOrWhiteSpace(jd.Location)))
                {
                    result.RestrictionViolations.Add(new RestrictionViolation
                    {
                        Category = "location_and_commute",
                        Rule = "Location & Commute Restriction",
                        Detail = $"Job location '{offRedLineCity.Value}' is outside the allowed Tel Aviv Light Rail Red Line (Shalma/Salame to Ramat Gan) and is not remote."
                    });
                }
            }

            // 3. Non-compete targets (prior to 2027-12-02)
            if (DateTime.Now < new DateTime(2027, 12, 2))
            {
                var nonCompeteMatch = Regex.Match(jd.Company ?? "", @"(?i)\b(Vector\s*Risk|Bank\s*Hapoalim|Bank\s*Leumi|Mizrahi[- ]?Tefahot|Israel\s*Discount\s*Bank|Discount\s*Bank|First\s*International\s*Bank|FIBI|Bloomberg|Refinitiv|LSEG|FactSet|MSCI)\b");
                if (nonCompeteMatch.Success)
                {
                    result.RestrictionViolations.Add(new RestrictionViolation
                    {
                        Category = "legal_non_compete",
                        Rule = "ICE Legal Non-Compete (active until 2027-12-02)",
                        Detail = $"Company '{jd.Company}' matches a prohibited ICE competitor, IPA client, or subcontractor ({nonCompeteMatch.Value})."
                    });
                }
            }

            result.Passed = result.RestrictionViolations.Count == 0 && result.MissingRequirements.Count == 0;
            return result;
        }

        private async Task<TailoredGenerationResponse> TailorDocumentsAsync(CandidateProfile profile, ExtractedJobDetails jd, string rawJdText, CancellationToken cancellationToken = default)
        {
            if (_geminiClient == null)
            {
                return FallbackTailoring(profile, jd);
            }

            string profileJson = BuildMinifiedProfileJson(profile);
            string jdJson = JsonSerializer.Serialize(jd);

            string prompt = $@"
You are a document compiler, not a creative writer. You are provided with my MASTER_FACTS and a target Job Description.

Rules:

1. You may ONLY select and reorder bullets that exist verbatim in MASTER_CV.

2. You are strictly forbidden from adding any degree, institution, language, skill, metric, or company not present in MASTER_CV.

3. Do NOT match job requirements if they do not exist in my facts (e.g., if the job asks for Hebrew and my profile says zero Hebrew, leave it out completely).

MASTER_FACTS (Candidate Master Profile):
{profileJson}

Target Job Details:
{jdJson}

Full Job Description context:
{(rawJdText.Length > 3000 ? rawJdText.Substring(0, 3000) : rawJdText)}

Compilation Requirements:
1. Compile CV:
   - TargetPosition: Exact position title matching the JD.
   - Summary: A compelling 3-4 sentence professional summary based ONLY on verified achievements and architectural scope in MASTER_FACTS. Do NOT claim unverified skills or tools.
   - HighlightedSkills: Select ONLY from the candidate's verified skills in MASTER_FACTS that match the target position. Strictly forbidden from inventing or adding skills or languages (e.g. Hebrew) not in MASTER_FACTS.
   - Experience: Select 3-5 of the candidate's most relevant roles from MASTER_FACTS. Under each role, you may ONLY select and reorder bullets that exist verbatim in MASTER_CV.
   - Education: Use the candidate's exact education entries from MASTER_FACTS. Strictly forbidden from adding, fabricating, or altering any degrees or institutions.
2. Compile Cover Letter:
   - Date: Today's date ({DateTime.Now:dd MMMM yyyy}).
   - RecruiterName: Recruiter name if known from JD, else null.
   - Salutation: 'Dear [RecruiterName],' or 'Dear Hiring Team at [Company],'
   - Paragraphs: 3-4 cohesive paragraphs referencing ONLY the candidate's authentic achievements, roles, and technologies from MASTER_FACTS. Strictly forbidden from claiming any language (such as Hebrew), skill, or qualification not present in MASTER_FACTS.

Return ONLY a single valid JSON object strictly matching this schema:
{{
  ""cv"": {{
    ""fullName"": ""{profile.FullName}"",
    ""targetPosition"": ""{jd.Position}"",
    ""targetCompany"": ""{jd.Company}"",
    ""email"": ""{profile.Email}"",
    ""phone"": ""{profile.Phone}"",
    ""location"": ""{profile.Location}"",
    ""linkedIn"": ""{profile.LinkedIn}"",
    ""gitHub"": ""{profile.GitHub}"",
    ""summary"": ""..."",
    ""highlightedSkills"": [""...""],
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
        ""degree"": ""..."",
        ""institution"": ""..."",
        ""year"": ""...""
      }}
    ]
  }},
  ""coverLetter"": {{
    ""fullName"": ""{profile.FullName}"",
    ""email"": ""{profile.Email}"",
    ""phone"": ""{profile.Phone}"",
    ""location"": ""{profile.Location}"",
    ""linkedIn"": ""{profile.LinkedIn}"",
    ""date"": ""{DateTime.Now:dd MMMM yyyy}"",
    ""targetCompany"": ""{jd.Company}"",
    ""targetPosition"": ""{jd.Position}"",
    ""recruiterName"": {(jd.Recruiter != null ? $"\"{jd.Recruiter}\"" : "null")},
    ""salutation"": ""..."",
    ""paragraphs"": [
      ""Paragraph 1: Motivation and interest in {jd.Company} for {jd.Position}..."",
      ""Paragraph 2: Technical competencies and relevant track record..."",
      ""Paragraph 3: Teamwork, problem-solving, and alignment with company goals..."",
      ""Paragraph 4: Conclusion and invitation to discuss...""
    ]
  }}
}}";

            try
            {
                string rawText = await GenerateJsonWithTimeoutAsync(prompt, 0.3f, GeminiCallTimeout, cancellationToken);
                string text = CleanJsonFence(rawText);
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var result = JsonSerializer.Deserialize<TailoredGenerationResponse>(text, options);
                if (result != null && result.Cv != null && result.CoverLetter != null)
                {
                    // Ensure Education strictly matches the authentic Master Profile (preventing any LLM hallucinations)
                    if (profile.Education != null && profile.Education.Any())
                    {
                        result.Cv.Education = profile.Education;
                    }
                    return result;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Processor] Gemini tailoring exception: {ex.Message}. Falling back to default tailoring.");
            }

            return FallbackTailoring(profile, jd);
        }

        private TailoredGenerationResponse FallbackTailoring(CandidateProfile profile, ExtractedJobDetails jd)
        {
            var cv = new TailoredCvModel
            {
                FullName = profile.FullName,
                TargetPosition = jd.Position ?? "Senior Software Engineer",
                TargetCompany = jd.Company ?? "Company",
                Email = profile.Email,
                Phone = profile.Phone,
                Location = profile.Location,
                LinkedIn = profile.LinkedIn,
                GitHub = profile.GitHub,
                Summary = $"High-impact Senior Engineer and Architect with proven success delivering scalable cloud and web solutions. Tailored for the {jd.Position} role at {jd.Company}.",
                HighlightedSkills = profile.CoreSkills.Any() ? profile.CoreSkills : new List<string> { "C#", ".NET Core", "Cloud Architecture", "Distributed Systems", "SQL" },
                Experience = profile.Experience,
                Education = profile.Education
            };

            var cl = new TailoredCoverLetterModel
            {
                FullName = profile.FullName,
                Email = profile.Email,
                Phone = profile.Phone,
                Location = profile.Location,
                LinkedIn = profile.LinkedIn,
                Date = DateTime.Now.ToString("dd MMMM yyyy"),
                TargetCompany = jd.Company ?? "Company",
                TargetPosition = jd.Position ?? "Senior Software Engineer",
                RecruiterName = jd.Recruiter,
                Salutation = !string.IsNullOrWhiteSpace(jd.Recruiter) ? $"Dear {jd.Recruiter}," : $"Dear Hiring Team at {jd.Company},",
                Paragraphs = new List<string>
                {
                    $"I am writing to express my strong interest in the {jd.Position} role at {jd.Company}. With extensive experience building high-performance, fault-tolerant backend and full-stack systems, I am excited about the opportunity to contribute to your engineering team.",
                    $"Throughout my career, I have led technical initiatives that improved platform throughput, reduced operational overhead, and elevated architectural standards. My deep background in .NET, distributed cloud services, and scalable web platforms aligns directly with {jd.Company}'s technical roadmap.",
                    $"I would love the opportunity to discuss how my skill set and enthusiasm can support {jd.Company}'s objectives. Thank you for your consideration, and I look forward to speaking with you."
                }
            };

            return new TailoredGenerationResponse { Cv = cv, CoverLetter = cl };
        }

        private ExtractedJobDetails ExtractHeuristic(string text)
        {
            var details = new ExtractedJobDetails();

            var labeledComp = Regex.Match(text, @"^\s*Company:\s*([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            if (labeledComp.Success) details.Company = labeledComp.Groups[1].Value.Trim();

            var labeledPos = Regex.Match(text, @"^\s*Position(?:\s+Title)?:\s*([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            if (labeledPos.Success) details.Position = labeledPos.Groups[1].Value.Trim();

            var labeledLoc = Regex.Match(text, @"^\s*Location:\s*([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            if (labeledLoc.Success) details.Location = labeledLoc.Groups[1].Value.Trim();

            // Look for Company logo or company name patterns
            if (string.IsNullOrEmpty(details.Company))
            {
                var compMatch = Regex.Match(text, @"Company logo for,\s*([^\r\n\.]+)", RegexOptions.IgnoreCase);
                if (compMatch.Success) details.Company = compMatch.Groups[1].Value.Trim();
            }

            if (string.IsNullOrEmpty(details.Company))
            {
                var aboutMatch = Regex.Match(text, @"About the company\s*\n+([A-Za-z0-9\s]+)\n", RegexOptions.IgnoreCase);
                if (aboutMatch.Success) details.Company = aboutMatch.Groups[1].Value.Trim();
            }

            // Look for Senior / Engineer position title
            if (string.IsNullOrEmpty(details.Position))
            {
                var posMatch = Regex.Match(text, @"(Senior [^\r\n]+(?:Engineer|Developer|Architect)[^\r\n]*)", RegexOptions.IgnoreCase);
                if (posMatch.Success) details.Position = posMatch.Groups[1].Value.Trim();
            }

            // Location
            if (string.IsNullOrEmpty(details.Location))
            {
                var locMatch = Regex.Match(text, @"(Israel[^\r\n]*|Tel Aviv[^\r\n]*)", RegexOptions.IgnoreCase);
                if (locMatch.Success) details.Location = locMatch.Groups[1].Value.Trim();
            }

            return details;
        }

        private static string FormatCanonicalJobDescription(string position, string company, string? location, string jdBody)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Position Title: {position}");
            sb.AppendLine($"Company: {company}");
            if (!string.IsNullOrWhiteSpace(location))
            {
                sb.AppendLine($"Location: {location.Trim()}");
            }
            sb.AppendLine();
            sb.Append(jdBody.Trim());
            return sb.ToString();
        }

        private static string ComputeContentHash(string content)
        {
            // Normalize whitespace and casing for consistent hash
            string normalized = Regex.Replace(content.ToLowerInvariant(), @"\s+", " ").Trim();
            using var sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
            return Convert.ToHexString(bytes);
        }

        private static string SanitizeFileName(string name)
        {
            string invalid = new string(Path.GetInvalidFileNameChars()) + " /\\:*?\"<>|";
            foreach (char c in invalid)
            {
                name = name.Replace(c, '_');
            }
            return Regex.Replace(name, @"_+", "_").Trim('_');
        }

        private static string CleanJsonFence(string text)
        {
            text = text.Trim();
            if (text.StartsWith("```json")) text = text.Substring(7);
            if (text.StartsWith("```")) text = text.Substring(3);
            if (text.EndsWith("```")) text = text.Substring(0, text.Length - 3);
            return text.Trim();
        }

        public static string FormatCvAsMarkdown(TailoredCvModel cv)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# {cv.FullName}");
            sb.AppendLine($"**{cv.TargetPosition}** | {cv.Location}");
            sb.AppendLine($"Email: {cv.Email} | Phone: {cv.Phone} | LinkedIn: {cv.LinkedIn}");
            sb.AppendLine();
            sb.AppendLine("## Professional Summary");
            sb.AppendLine(cv.Summary);
            sb.AppendLine();
            if (cv.HighlightedSkills != null && cv.HighlightedSkills.Any())
            {
                sb.AppendLine("## Core Competencies & Tech Stack");
                sb.AppendLine(string.Join(" • ", cv.HighlightedSkills));
                sb.AppendLine();
            }
            if (cv.Experience != null && cv.Experience.Any())
            {
                sb.AppendLine("## Professional Experience");
                foreach (var exp in cv.Experience)
                {
                    sb.AppendLine($"### {exp.Role} — {exp.Company} ({exp.Period})");
                    if (exp.Technologies != null && exp.Technologies.Any())
                    {
                        sb.AppendLine($"*Technologies: {string.Join(", ", exp.Technologies)}*");
                    }
                    if (exp.Highlights != null)
                    {
                        foreach (var h in exp.Highlights)
                        {
                            sb.AppendLine($"- {h}");
                        }
                    }
                    sb.AppendLine();
                }
            }
            if (cv.Education != null && cv.Education.Any())
            {
                sb.AppendLine("## Education");
                foreach (var edu in cv.Education)
                {
                    sb.AppendLine($"- **{edu.Degree}**, {edu.Institution} ({edu.Year})");
                }
                sb.AppendLine();
            }
            return sb.ToString().Trim();
        }

        public static string FormatCoverLetterAsMarkdown(TailoredCoverLetterModel cl)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# Cover Letter — {cl.FullName}");
            sb.AppendLine($"{cl.Email} | {cl.Phone} | {cl.Location}");
            sb.AppendLine();
            sb.AppendLine($"**Date:** {cl.Date}");
            sb.AppendLine($"**Application for:** {cl.TargetPosition} at {cl.TargetCompany}");
            sb.AppendLine();
            string salutation = string.IsNullOrWhiteSpace(cl.Salutation)
                ? (!string.IsNullOrWhiteSpace(cl.RecruiterName) ? $"Dear {cl.RecruiterName}," : $"Dear Hiring Team at {cl.TargetCompany},")
                : cl.Salutation;
            sb.AppendLine(salutation);
            sb.AppendLine();
            foreach (var p in cl.Paragraphs)
            {
                sb.AppendLine(p);
                sb.AppendLine();
            }
            sb.AppendLine("Sincerely,");
            sb.AppendLine($"**{cl.FullName}**");
            return sb.ToString().Trim();
        }
    }
}
