using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;

namespace JobHuntingAgent.Database
{
    public static class PdfCompression
    {
        public static byte[] Compress(byte[] rawBytes)
        {
            if (rawBytes == null || rawBytes.Length == 0)
                return Array.Empty<byte>();

            // Avoid double-compressing if already GZip
            if (IsGZip(rawBytes))
                return rawBytes;

            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(rawBytes, 0, rawBytes.Length);
            }
            return output.ToArray();
        }

        public static byte[] Decompress(byte[] storedBytes)
        {
            if (storedBytes == null || storedBytes.Length == 0)
                return Array.Empty<byte>();

            if (!IsGZip(storedBytes))
                return storedBytes;

            using var input = new MemoryStream(storedBytes);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);
            return output.ToArray();
        }

        public static byte[] CompressText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return Array.Empty<byte>();

            return Compress(Encoding.UTF8.GetBytes(text));
        }

        public static string DecompressText(byte[] storedBytes)
        {
            if (storedBytes == null || storedBytes.Length == 0)
                return string.Empty;

            byte[] raw = Decompress(storedBytes);
            return Encoding.UTF8.GetString(raw);
        }

        public static bool IsGZip(byte[] data)
        {
            return data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B;
        }
    }

    public class JobApplicationDb
    {
        private readonly string _connectionString;

        public JobApplicationDb(string dbPath = "jobhunting.db")
        {
            _connectionString = $"Data Source={dbPath}";
            Initialize();
        }

        public void Initialize()
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string createTablesSql = @"
                CREATE TABLE IF NOT EXISTS JobApplications (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    JobHash TEXT NOT NULL,
                    Company TEXT NOT NULL,
                    Position TEXT NOT NULL,
                    Location TEXT,
                    Recruiter TEXT,
                    DateGenerated TEXT NOT NULL,
                    CvFileName TEXT NOT NULL,
                    CvPath TEXT NOT NULL,
                    Cv BLOB,
                    CoverLetterFileName TEXT NOT NULL,
                    CoverLetterPath TEXT NOT NULL,
                    CoverLetter BLOB,
                    FolderDirectory TEXT NOT NULL,
                    Status TEXT NOT NULL DEFAULT 'Applied',
                    SubmissionDateTime TEXT,
                    JobDescription BLOB,
                    JobDescriptionPath TEXT,
                    SourceUrl TEXT,
                    RawJobDescription TEXT,
                    CreatedAt TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_job_hash ON JobApplications(JobHash);
                CREATE INDEX IF NOT EXISTS idx_company_pos ON JobApplications(Company, Position);

                CREATE TABLE IF NOT EXISTS LearnedKnowledge (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ProfileJson TEXT NOT NULL,
                    MasterCvPath TEXT,
                    CoverLetterTemplatePath TEXT,
                    LastUpdated TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS ProcessingMetrics (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ApplicationId INTEGER,
                    Timestamp TEXT NOT NULL,
                    Source TEXT,
                    Company TEXT,
                    Position TEXT,
                    Success INTEGER NOT NULL,
                    ErrorCode TEXT,
                    ModelName TEXT,
                    InputChars INTEGER NOT NULL DEFAULT 0,
                    ExtractMs INTEGER NOT NULL DEFAULT 0,
                    ValidateMs INTEGER NOT NULL DEFAULT 0,
                    TailorMs INTEGER NOT NULL DEFAULT 0,
                    RenderAndSaveMs INTEGER NOT NULL DEFAULT 0,
                    TotalMs INTEGER NOT NULL DEFAULT 0,
                    JdRawBytes INTEGER NOT NULL DEFAULT 0,
                    JdCompressedBytes INTEGER NOT NULL DEFAULT 0,
                    CvRawBytes INTEGER NOT NULL DEFAULT 0,
                    CvCompressedBytes INTEGER NOT NULL DEFAULT 0,
                    CoverLetterRawBytes INTEGER NOT NULL DEFAULT 0,
                    CoverLetterCompressedBytes INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_metrics_timestamp ON ProcessingMetrics(Timestamp);
            ";

            using var cmd = new SqliteCommand(createTablesSql, connection);
            cmd.ExecuteNonQuery();

            EnsureColumnsAndBackfill(connection);
        }

        private static void EnsureColumnsAndBackfill(SqliteConnection connection)
        {
            var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var pragma = new SqliteCommand("PRAGMA table_info(JobApplications);", connection))
            using (var reader = pragma.ExecuteReader())
            {
                while (reader.Read())
                {
                    existingCols.Add(reader.GetString(1));
                }
            }

            if (!existingCols.Contains("JobDescription"))
            {
                using var alter = new SqliteCommand("ALTER TABLE JobApplications ADD COLUMN JobDescription BLOB;", connection);
                alter.ExecuteNonQuery();
            }

            if (!existingCols.Contains("JobDescriptionPath"))
            {
                using var alter = new SqliteCommand("ALTER TABLE JobApplications ADD COLUMN JobDescriptionPath TEXT;", connection);
                alter.ExecuteNonQuery();
            }

            if (!existingCols.Contains("SourceUrl"))
            {
                using var alter = new SqliteCommand("ALTER TABLE JobApplications ADD COLUMN SourceUrl TEXT;", connection);
                alter.ExecuteNonQuery();
            }

            if (!existingCols.Contains("Cv"))
            {
                using var alter = new SqliteCommand("ALTER TABLE JobApplications ADD COLUMN Cv BLOB;", connection);
                alter.ExecuteNonQuery();
            }

            if (!existingCols.Contains("CoverLetter"))
            {
                using var alter = new SqliteCommand("ALTER TABLE JobApplications ADD COLUMN CoverLetter BLOB;", connection);
                alter.ExecuteNonQuery();
            }

            // Backfill compressed binary Cv / CoverLetter PDFs for legacy rows where files exist on disk
            var pdfRowsToBackfill = new List<(int Id, string CvPath, string CoverLetterPath, bool HasCv, bool HasCl)>();
            using (var selectPdf = new SqliteCommand(
                "SELECT Id, CvPath, CoverLetterPath, Cv IS NOT NULL, CoverLetter IS NOT NULL FROM JobApplications WHERE Cv IS NULL OR CoverLetter IS NULL;",
                connection))
            using (var reader = selectPdf.ExecuteReader())
            {
                while (reader.Read())
                {
                    pdfRowsToBackfill.Add((
                        reader.GetInt32(0),
                        reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                        reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                        !reader.IsDBNull(3) && reader.GetInt32(3) != 0,
                        !reader.IsDBNull(4) && reader.GetInt32(4) != 0
                    ));
                }
            }

            foreach (var row in pdfRowsToBackfill)
            {
                byte[]? compressedCv = null;
                byte[]? compressedCl = null;

                if (!row.HasCv && !string.IsNullOrWhiteSpace(row.CvPath) && File.Exists(row.CvPath))
                {
                    try { compressedCv = PdfCompression.Compress(File.ReadAllBytes(row.CvPath)); } catch { }
                }

                if (!row.HasCl && !string.IsNullOrWhiteSpace(row.CoverLetterPath) && File.Exists(row.CoverLetterPath))
                {
                    try { compressedCl = PdfCompression.Compress(File.ReadAllBytes(row.CoverLetterPath)); } catch { }
                }

                if (compressedCv != null || compressedCl != null)
                {
                    using var update = new SqliteCommand(
                        "UPDATE JobApplications SET Cv = COALESCE(@Cv, Cv), CoverLetter = COALESCE(@CoverLetter, CoverLetter) WHERE Id = @Id;",
                        connection);
                    update.Parameters.Add("@Cv", SqliteType.Blob).Value = (object?)compressedCv ?? DBNull.Value;
                    update.Parameters.Add("@CoverLetter", SqliteType.Blob).Value = (object?)compressedCl ?? DBNull.Value;
                    update.Parameters.AddWithValue("@Id", row.Id);
                    update.ExecuteNonQuery();
                }
            }

            // Backfill and GZip-compress JobDescription BLOB for legacy rows (missing or stored as uncompressed TEXT)
            var rowsToBackfill = new List<(int Id, string FolderDir, string? ExistingJdText, string? RawJd, string? JdPath)>();
            using (var select = new SqliteCommand(
                "SELECT Id, FolderDirectory, CASE WHEN typeof(JobDescription) = 'text' THEN JobDescription ELSE NULL END, RawJobDescription, JobDescriptionPath FROM JobApplications WHERE JobDescription IS NULL OR typeof(JobDescription) != 'blob';",
                connection))
            using (var reader = select.ExecuteReader())
            {
                while (reader.Read())
                {
                    rowsToBackfill.Add((
                        reader.GetInt32(0),
                        reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4)
                    ));
                }
            }

            foreach (var row in rowsToBackfill)
            {
                string? jdPath = row.JdPath;
                string? fullJd = row.ExistingJdText;

                if (string.IsNullOrWhiteSpace(fullJd) && !string.IsNullOrWhiteSpace(row.FolderDir))
                {
                    string candidatePath = Path.Combine(row.FolderDir, "JobDescription.txt");
                    if (File.Exists(candidatePath))
                    {
                        jdPath = candidatePath;
                        try
                        {
                            fullJd = File.ReadAllText(candidatePath);
                        }
                        catch { }
                    }
                }

                if (string.IsNullOrWhiteSpace(fullJd))
                {
                    fullJd = row.RawJd;
                }

                if (!string.IsNullOrWhiteSpace(fullJd))
                {
                    byte[] compressedJd = PdfCompression.CompressText(fullJd);
                    using var update = new SqliteCommand(
                        "UPDATE JobApplications SET JobDescription = @Jd, JobDescriptionPath = COALESCE(@JdPath, JobDescriptionPath), RawJobDescription = NULL WHERE Id = @Id;",
                        connection);
                    update.Parameters.Add("@Jd", SqliteType.Blob).Value = compressedJd;
                    update.Parameters.AddWithValue("@JdPath", (object?)jdPath ?? DBNull.Value);
                    update.Parameters.AddWithValue("@Id", row.Id);
                    update.ExecuteNonQuery();
                }
                else if (!string.IsNullOrWhiteSpace(jdPath))
                {
                    using var update = new SqliteCommand(
                        "UPDATE JobApplications SET JobDescriptionPath = @JdPath WHERE Id = @Id;",
                        connection);
                    update.Parameters.AddWithValue("@JdPath", jdPath);
                    update.Parameters.AddWithValue("@Id", row.Id);
                    update.ExecuteNonQuery();
                }
            }
        }

        public const string StatusRejectedDoNotReach = "Rejected/don't reach";

        public static bool IsRejectedDoNotReachStatus(string? status)
        {
            if (string.IsNullOrWhiteSpace(status)) return false;
            string s = status.Trim();
            return s.Equals(StatusRejectedDoNotReach, StringComparison.OrdinalIgnoreCase)
                || s.Contains("don't reach", StringComparison.OrdinalIgnoreCase)
                || s.Contains("dont reach", StringComparison.OrdinalIgnoreCase)
                || s.Contains("do not reach", StringComparison.OrdinalIgnoreCase);
        }

        public (bool IsBlocked, JobApplicationRecord? BlockedRecord) CheckCompanyDoNotReach(string company)
        {
            if (string.IsNullOrWhiteSpace(company))
                return (false, null);

            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string query = @"
                SELECT Id, JobHash, Company, Position, Location, Recruiter, DateGenerated,
                       CvFileName, CvPath, CoverLetterFileName, CoverLetterPath, FolderDirectory,
                       Status, SubmissionDateTime, JobDescriptionPath, SourceUrl,
                       RawJobDescription, CreatedAt,
                       COALESCE(LENGTH(Cv), 0), COALESCE(LENGTH(CoverLetter), 0), COALESCE(LENGTH(JobDescription), 0)
                FROM JobApplications
                WHERE LOWER(TRIM(Company)) = LOWER(TRIM(@Company))
                  AND (
                      LOWER(TRIM(Status)) = LOWER(@ExactStatus)
                      OR LOWER(Status) LIKE '%don''t reach%'
                      OR LOWER(Status) LIKE '%dont reach%'
                      OR LOWER(Status) LIKE '%do not reach%'
                  )
                ORDER BY Id DESC
                LIMIT 1";

            using var cmd = new SqliteCommand(query, connection);
            cmd.Parameters.AddWithValue("@Company", company.Trim());
            cmd.Parameters.AddWithValue("@ExactStatus", StatusRejectedDoNotReach);

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                var record = ReadRecord(reader, includeBlobs: false);
                return (true, record);
            }

            return (false, null);
        }

        public (bool IsDuplicate, JobApplicationRecord? ExistingRecord) CheckDuplicate(string jobHash, string company, string position)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            // Check exact hash match
            string query = @"
                SELECT Id, JobHash, Company, Position, Location, Recruiter, DateGenerated,
                       CvFileName, CvPath, CoverLetterFileName, CoverLetterPath, FolderDirectory,
                       Status, SubmissionDateTime, JobDescriptionPath, SourceUrl,
                       RawJobDescription, CreatedAt,
                       COALESCE(LENGTH(Cv), 0), COALESCE(LENGTH(CoverLetter), 0), COALESCE(LENGTH(JobDescription), 0)
                FROM JobApplications
                WHERE JobHash = @JobHash OR (LOWER(Company) = LOWER(@Company) AND LOWER(Position) = LOWER(@Position))
                LIMIT 1";

            using var cmd = new SqliteCommand(query, connection);
            cmd.Parameters.AddWithValue("@JobHash", jobHash);
            cmd.Parameters.AddWithValue("@Company", company);
            cmd.Parameters.AddWithValue("@Position", position);

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                var record = ReadRecord(reader, includeBlobs: false);
                return (true, record);
            }

            return (false, null);
        }

        public int SaveApplication(JobApplicationRecord record)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            // Always compress CV, Cover Letter, and Job Description before storing as binary BLOBs
            byte[]? compressedCv = record.Cv != null && record.Cv.Length > 0
                ? PdfCompression.Compress(record.Cv)
                : null;
            byte[]? compressedCl = record.CoverLetter != null && record.CoverLetter.Length > 0
                ? PdfCompression.Compress(record.CoverLetter)
                : null;
            string? jdSourceText = !string.IsNullOrWhiteSpace(record.JobDescription)
                ? record.JobDescription
                : record.RawJobDescription;
            byte[]? compressedJd = !string.IsNullOrWhiteSpace(jdSourceText)
                ? PdfCompression.CompressText(jdSourceText)
                : null;

            record.Cv = compressedCv;
            record.CvCompressedBytes = compressedCv?.Length ?? 0;
            record.CoverLetter = compressedCl;
            record.CoverLetterCompressedBytes = compressedCl?.Length ?? 0;
            record.JobDescriptionCompressedBytes = compressedJd?.Length ?? 0;

            string insertSql = @"
                INSERT INTO JobApplications (
                    JobHash, Company, Position, Location, Recruiter, DateGenerated,
                    CvFileName, CvPath, Cv, CoverLetterFileName, CoverLetterPath, CoverLetter,
                    FolderDirectory, Status, SubmissionDateTime, JobDescription, JobDescriptionPath,
                    SourceUrl, RawJobDescription, CreatedAt
                ) VALUES (
                    @JobHash, @Company, @Position, @Location, @Recruiter, @DateGenerated,
                    @CvFileName, @CvPath, @Cv, @CoverLetterFileName, @CoverLetterPath, @CoverLetter,
                    @FolderDirectory, @Status, @SubmissionDateTime, @JobDescription, @JobDescriptionPath,
                    @SourceUrl, @RawJobDescription, @CreatedAt
                );
                SELECT last_insert_rowid();";

            using var cmd = new SqliteCommand(insertSql, connection);
            cmd.Parameters.AddWithValue("@JobHash", record.JobHash);
            cmd.Parameters.AddWithValue("@Company", record.Company);
            cmd.Parameters.AddWithValue("@Position", record.Position);
            cmd.Parameters.AddWithValue("@Location", (object?)record.Location ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Recruiter", (object?)record.Recruiter ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DateGenerated", record.DateGenerated);
            cmd.Parameters.AddWithValue("@CvFileName", record.CvFileName);
            cmd.Parameters.AddWithValue("@CvPath", record.CvPath);
            cmd.Parameters.Add("@Cv", SqliteType.Blob).Value = (object?)compressedCv ?? DBNull.Value;
            cmd.Parameters.AddWithValue("@CoverLetterFileName", record.CoverLetterFileName);
            cmd.Parameters.AddWithValue("@CoverLetterPath", record.CoverLetterPath);
            cmd.Parameters.Add("@CoverLetter", SqliteType.Blob).Value = (object?)compressedCl ?? DBNull.Value;
            cmd.Parameters.AddWithValue("@FolderDirectory", record.FolderDirectory);
            cmd.Parameters.AddWithValue("@Status", record.Status);
            cmd.Parameters.AddWithValue("@SubmissionDateTime", (object?)record.SubmissionDateTime ?? DBNull.Value);
            cmd.Parameters.Add("@JobDescription", SqliteType.Blob).Value = (object?)compressedJd ?? DBNull.Value;
            cmd.Parameters.AddWithValue("@JobDescriptionPath", (object?)record.JobDescriptionPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SourceUrl", (object?)record.SourceUrl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@RawJobDescription", DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedAt", record.CreatedAt);

            record.Id = Convert.ToInt32(cmd.ExecuteScalar());
            return record.Id;
        }

        public List<JobApplicationRecord> GetApplications()
        {
            var list = new List<JobApplicationRecord>();
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            // Select LENGTH(Cv), LENGTH(CoverLetter), LENGTH(JobDescription) for lightweight listing
            string query = @"
                SELECT Id, JobHash, Company, Position, Location, Recruiter, DateGenerated,
                       CvFileName, CvPath, CoverLetterFileName, CoverLetterPath, FolderDirectory,
                       Status, SubmissionDateTime, JobDescriptionPath, SourceUrl,
                       RawJobDescription, CreatedAt,
                       COALESCE(LENGTH(Cv), 0), COALESCE(LENGTH(CoverLetter), 0), COALESCE(LENGTH(JobDescription), 0)
                FROM JobApplications
                ORDER BY Id DESC";

            using var cmd = new SqliteCommand(query, connection);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadRecord(reader, includeBlobs: false));
            }

            return list;
        }

        public JobApplicationRecord? GetApplicationById(int id, bool includeBlobs = false)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string query = includeBlobs
                ? @"
                SELECT Id, JobHash, Company, Position, Location, Recruiter, DateGenerated,
                       CvFileName, CvPath, CoverLetterFileName, CoverLetterPath, FolderDirectory,
                       Status, SubmissionDateTime, JobDescriptionPath, SourceUrl,
                       RawJobDescription, CreatedAt,
                       COALESCE(LENGTH(Cv), 0), COALESCE(LENGTH(CoverLetter), 0), COALESCE(LENGTH(JobDescription), 0),
                       Cv, CoverLetter, JobDescription
                FROM JobApplications
                WHERE Id = @Id
                LIMIT 1"
                : @"
                SELECT Id, JobHash, Company, Position, Location, Recruiter, DateGenerated,
                       CvFileName, CvPath, CoverLetterFileName, CoverLetterPath, FolderDirectory,
                       Status, SubmissionDateTime, JobDescriptionPath, SourceUrl,
                       RawJobDescription, CreatedAt,
                       COALESCE(LENGTH(Cv), 0), COALESCE(LENGTH(CoverLetter), 0), COALESCE(LENGTH(JobDescription), 0)
                FROM JobApplications
                WHERE Id = @Id
                LIMIT 1";

            using var cmd = new SqliteCommand(query, connection);
            cmd.Parameters.AddWithValue("@Id", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadRecord(reader, includeBlobs) : null;
        }

        public (JobApplicationRecord Record, string? JobDescriptionText)? GetDecompressedJobDescription(int id)
        {
            var record = GetApplicationById(id, includeBlobs: true);
            if (record == null) return null;

            string? jdText = record.JobDescription;
            if (string.IsNullOrWhiteSpace(jdText) && !string.IsNullOrWhiteSpace(record.JobDescriptionPath) && File.Exists(record.JobDescriptionPath))
            {
                jdText = File.ReadAllText(record.JobDescriptionPath);
            }
            if (string.IsNullOrWhiteSpace(jdText) && !string.IsNullOrWhiteSpace(record.FolderDirectory))
            {
                string fallbackPath = Path.Combine(record.FolderDirectory, "JobDescription.txt");
                if (File.Exists(fallbackPath))
                {
                    jdText = File.ReadAllText(fallbackPath);
                }
            }
            if (string.IsNullOrWhiteSpace(jdText))
            {
                jdText = record.RawJobDescription;
            }

            return (record, jdText);
        }

        public (byte[]? PdfBytes, string FileName)? GetDecompressedCvPdf(int id)
        {
            var record = GetApplicationById(id, includeBlobs: true);
            if (record == null) return null;

            string fileName = !string.IsNullOrWhiteSpace(record.CvFileName) ? record.CvFileName : $"CV_{id}.pdf";
            if (record.Cv != null && record.Cv.Length > 0)
            {
                return (PdfCompression.Decompress(record.Cv), fileName);
            }
            if (!string.IsNullOrWhiteSpace(record.CvPath) && File.Exists(record.CvPath))
            {
                return (File.ReadAllBytes(record.CvPath), fileName);
            }
            return (null, fileName);
        }

        public (byte[]? PdfBytes, string FileName)? GetDecompressedCoverLetterPdf(int id)
        {
            var record = GetApplicationById(id, includeBlobs: true);
            if (record == null) return null;

            string fileName = !string.IsNullOrWhiteSpace(record.CoverLetterFileName) ? record.CoverLetterFileName : $"CoverLetter_{id}.pdf";
            if (record.CoverLetter != null && record.CoverLetter.Length > 0)
            {
                return (PdfCompression.Decompress(record.CoverLetter), fileName);
            }
            if (!string.IsNullOrWhiteSpace(record.CoverLetterPath) && File.Exists(record.CoverLetterPath))
            {
                return (File.ReadAllBytes(record.CoverLetterPath), fileName);
            }
            return (null, fileName);
        }

        public bool UpdateStatus(int id, string newStatus, string? submissionDateTime = null)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string updateSql = submissionDateTime != null
                ? "UPDATE JobApplications SET Status = @Status, SubmissionDateTime = @SubmissionDateTime WHERE Id = @Id"
                : "UPDATE JobApplications SET Status = @Status WHERE Id = @Id";

            using var cmd = new SqliteCommand(updateSql, connection);
            cmd.Parameters.AddWithValue("@Status", newStatus);
            cmd.Parameters.AddWithValue("@Id", id);
            if (submissionDateTime != null)
            {
                cmd.Parameters.AddWithValue("@SubmissionDateTime", submissionDateTime);
            }

            return cmd.ExecuteNonQuery() > 0;
        }

        public JobApplicationRecord? DeleteApplication(int id)
        {
            var existing = GetApplicationById(id, includeBlobs: false);
            if (existing == null) return null;

            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            using var cmd = new SqliteCommand("DELETE FROM JobApplications WHERE Id = @Id", connection);
            cmd.Parameters.AddWithValue("@Id", id);
            int rows = cmd.ExecuteNonQuery();
            return rows > 0 ? existing : null;
        }

        public void SaveMetric(ProcessingMetricRecord metric)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string sql = @"
                INSERT INTO ProcessingMetrics (
                    ApplicationId, Timestamp, Source, Company, Position, Success, ErrorCode, ModelName,
                    InputChars, ExtractMs, ValidateMs, TailorMs, RenderAndSaveMs, TotalMs,
                    JdRawBytes, JdCompressedBytes, CvRawBytes, CvCompressedBytes, CoverLetterRawBytes, CoverLetterCompressedBytes
                ) VALUES (
                    @ApplicationId, @Timestamp, @Source, @Company, @Position, @Success, @ErrorCode, @ModelName,
                    @InputChars, @ExtractMs, @ValidateMs, @TailorMs, @RenderAndSaveMs, @TotalMs,
                    @JdRawBytes, @JdCompressedBytes, @CvRawBytes, @CvCompressedBytes, @CoverLetterRawBytes, @CoverLetterCompressedBytes
                );";

            using var cmd = new SqliteCommand(sql, connection);
            cmd.Parameters.AddWithValue("@ApplicationId", (object?)metric.ApplicationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Timestamp", string.IsNullOrWhiteSpace(metric.Timestamp) ? DateTime.UtcNow.ToString("o") : metric.Timestamp);
            cmd.Parameters.AddWithValue("@Source", (object?)metric.Source ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Company", (object?)metric.Company ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Position", (object?)metric.Position ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Success", metric.Success ? 1 : 0);
            cmd.Parameters.AddWithValue("@ErrorCode", (object?)metric.ErrorCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ModelName", (object?)metric.ModelName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@InputChars", metric.InputChars);
            cmd.Parameters.AddWithValue("@ExtractMs", metric.ExtractMs);
            cmd.Parameters.AddWithValue("@ValidateMs", metric.ValidateMs);
            cmd.Parameters.AddWithValue("@TailorMs", metric.TailorMs);
            cmd.Parameters.AddWithValue("@RenderAndSaveMs", metric.RenderAndSaveMs);
            cmd.Parameters.AddWithValue("@TotalMs", metric.TotalMs);
            cmd.Parameters.AddWithValue("@JdRawBytes", metric.JdRawBytes);
            cmd.Parameters.AddWithValue("@JdCompressedBytes", metric.JdCompressedBytes);
            cmd.Parameters.AddWithValue("@CvRawBytes", metric.CvRawBytes);
            cmd.Parameters.AddWithValue("@CvCompressedBytes", metric.CvCompressedBytes);
            cmd.Parameters.AddWithValue("@CoverLetterRawBytes", metric.CoverLetterRawBytes);
            cmd.Parameters.AddWithValue("@CoverLetterCompressedBytes", metric.CoverLetterCompressedBytes);

            cmd.ExecuteNonQuery();
        }

        public List<ProcessingMetricRecord> GetMetrics(int limit = 50)
        {
            var list = new List<ProcessingMetricRecord>();
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string query = @"
                SELECT Id, ApplicationId, Timestamp, Source, Company, Position, Success, ErrorCode, ModelName,
                       InputChars, ExtractMs, ValidateMs, TailorMs, RenderAndSaveMs, TotalMs,
                       JdRawBytes, JdCompressedBytes, CvRawBytes, CvCompressedBytes, CoverLetterRawBytes, CoverLetterCompressedBytes
                FROM ProcessingMetrics
                ORDER BY Id DESC
                LIMIT @Limit";

            using var cmd = new SqliteCommand(query, connection);
            cmd.Parameters.AddWithValue("@Limit", Math.Clamp(limit, 1, 500));

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new ProcessingMetricRecord
                {
                    Id = reader.GetInt32(0),
                    ApplicationId = reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    Timestamp = reader.GetString(2),
                    Source = reader.IsDBNull(3) ? null : reader.GetString(3),
                    Company = reader.IsDBNull(4) ? null : reader.GetString(4),
                    Position = reader.IsDBNull(5) ? null : reader.GetString(5),
                    Success = reader.GetInt32(6) != 0,
                    ErrorCode = reader.IsDBNull(7) ? null : reader.GetString(7),
                    ModelName = reader.IsDBNull(8) ? null : reader.GetString(8),
                    InputChars = reader.GetInt32(9),
                    ExtractMs = reader.GetInt64(10),
                    ValidateMs = reader.GetInt64(11),
                    TailorMs = reader.GetInt64(12),
                    RenderAndSaveMs = reader.GetInt64(13),
                    TotalMs = reader.GetInt64(14),
                    JdRawBytes = reader.GetInt32(15),
                    JdCompressedBytes = reader.GetInt32(16),
                    CvRawBytes = reader.GetInt32(17),
                    CvCompressedBytes = reader.GetInt32(18),
                    CoverLetterRawBytes = reader.GetInt32(19),
                    CoverLetterCompressedBytes = reader.GetInt32(20)
                });
            }

            return list;
        }

        public ProcessingMetricsSummary GetMetricsSummary()
        {
            var summary = new ProcessingMetricsSummary();
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string aggSql = @"
                SELECT COUNT(*),
                       COALESCE(SUM(CASE WHEN Success = 1 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN Success = 0 THEN 1 ELSE 0 END), 0),
                       COALESCE(AVG(TotalMs), 0),
                       COALESCE(AVG(ExtractMs), 0),
                       COALESCE(AVG(ValidateMs), 0),
                       COALESCE(AVG(TailorMs), 0),
                       COALESCE(AVG(RenderAndSaveMs), 0),
                       COALESCE(MAX(TotalMs), 0)
                FROM ProcessingMetrics";

            using (var cmd = new SqliteCommand(aggSql, connection))
            using (var reader = cmd.ExecuteReader())
            {
                if (reader.Read())
                {
                    summary.TotalRuns = reader.GetInt32(0);
                    summary.SuccessCount = reader.GetInt32(1);
                    summary.RejectedOrFailedCount = reader.GetInt32(2);
                    summary.AvgTotalMs = Math.Round(reader.GetDouble(3), 1);
                    summary.AvgExtractMs = Math.Round(reader.GetDouble(4), 1);
                    summary.AvgValidateMs = Math.Round(reader.GetDouble(5), 1);
                    summary.AvgTailorMs = Math.Round(reader.GetDouble(6), 1);
                    summary.AvgRenderAndSaveMs = Math.Round(reader.GetDouble(7), 1);
                    summary.MaxTotalMs = reader.GetInt64(8);
                }
            }

            string errSql = @"
                SELECT COALESCE(ErrorCode, 'UNKNOWN'), COUNT(*)
                FROM ProcessingMetrics
                WHERE Success = 0
                GROUP BY COALESCE(ErrorCode, 'UNKNOWN')";

            using (var cmd = new SqliteCommand(errSql, connection))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    summary.ErrorBreakdown[reader.GetString(0)] = reader.GetInt32(1);
                }
            }

            return summary;
        }

        public void SaveLearnedProfile(string profileJson, string? masterCvPath, string? coverLetterTemplatePath)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string sql = @"
                DELETE FROM LearnedKnowledge;
                INSERT INTO LearnedKnowledge (ProfileJson, MasterCvPath, CoverLetterTemplatePath, LastUpdated)
                VALUES (@ProfileJson, @MasterCvPath, @CoverLetterTemplatePath, @LastUpdated);";

            using var cmd = new SqliteCommand(sql, connection);
            cmd.Parameters.AddWithValue("@ProfileJson", profileJson);
            cmd.Parameters.AddWithValue("@MasterCvPath", (object?)masterCvPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CoverLetterTemplatePath", (object?)coverLetterTemplatePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LastUpdated", DateTime.UtcNow.ToString("o"));

            cmd.ExecuteNonQuery();
        }

        public LearnedProfileRecord? GetLearnedProfile()
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string sql = "SELECT Id, ProfileJson, MasterCvPath, CoverLetterTemplatePath, LastUpdated FROM LearnedKnowledge LIMIT 1";
            using var cmd = new SqliteCommand(sql, connection);
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return new LearnedProfileRecord
                {
                    Id = reader.GetInt32(0),
                    ProfileJson = reader.GetString(1),
                    MasterCvPath = reader.IsDBNull(2) ? null : reader.GetString(2),
                    CoverLetterTemplatePath = reader.IsDBNull(3) ? null : reader.GetString(3),
                    LastUpdated = reader.GetString(4)
                };
            }

            return null;
        }

        private static JobApplicationRecord ReadRecord(SqliteDataReader reader, bool includeBlobs)
        {
            var record = new JobApplicationRecord
            {
                Id = reader.GetInt32(0),
                JobHash = reader.GetString(1),
                Company = reader.GetString(2),
                Position = reader.GetString(3),
                Location = reader.IsDBNull(4) ? null : reader.GetString(4),
                Recruiter = reader.IsDBNull(5) ? null : reader.GetString(5),
                DateGenerated = reader.GetString(6),
                CvFileName = reader.GetString(7),
                CvPath = reader.GetString(8),
                CoverLetterFileName = reader.GetString(9),
                CoverLetterPath = reader.GetString(10),
                FolderDirectory = reader.GetString(11),
                Status = reader.GetString(12),
                SubmissionDateTime = reader.IsDBNull(13) ? null : reader.GetString(13),
                JobDescriptionPath = reader.IsDBNull(14) ? null : reader.GetString(14),
                SourceUrl = reader.IsDBNull(15) ? null : reader.GetString(15),
                RawJobDescription = reader.IsDBNull(16) ? null : reader.GetString(16),
                CreatedAt = reader.GetString(17),
                CvCompressedBytes = reader.IsDBNull(18) ? 0 : reader.GetInt32(18),
                CoverLetterCompressedBytes = reader.IsDBNull(19) ? 0 : reader.GetInt32(19),
                JobDescriptionCompressedBytes = reader.IsDBNull(20) ? 0 : reader.GetInt32(20)
            };

            if (includeBlobs)
            {
                record.Cv = reader.IsDBNull(21) ? null : (byte[])reader[21];
                record.CoverLetter = reader.IsDBNull(22) ? null : (byte[])reader[22];
                if (!reader.IsDBNull(23))
                {
                    object jdObj = reader[23];
                    record.JobDescription = jdObj switch
                    {
                        byte[] bytes => PdfCompression.DecompressText(bytes),
                        string s => s,
                        _ => jdObj.ToString()
                    };
                }
            }

            return record;
        }
    }
}
