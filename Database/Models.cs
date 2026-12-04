using System;
using System.Text.Json.Serialization;

namespace JobHuntingAgent.Database
{
    public class JobApplicationRecord
    {
        public int Id { get; set; }
        public string JobHash { get; set; } = string.Empty;
        public string Company { get; set; } = string.Empty;
        public string Position { get; set; } = string.Empty;
        public string? Location { get; set; }
        public string? Recruiter { get; set; }
        public string DateGenerated { get; set; } = string.Empty;
        public string CvFileName { get; set; } = string.Empty;
        public string CvPath { get; set; } = string.Empty;
        [JsonIgnore]
        public byte[]? Cv { get; set; }
        public int CvCompressedBytes { get; set; }
        public bool HasCvPdf => CvCompressedBytes > 0 || (Cv != null && Cv.Length > 0) || !string.IsNullOrWhiteSpace(CvPath);
        public string CoverLetterFileName { get; set; } = string.Empty;
        public string CoverLetterPath { get; set; } = string.Empty;
        [JsonIgnore]
        public byte[]? CoverLetter { get; set; }
        public int CoverLetterCompressedBytes { get; set; }
        public bool HasCoverLetterPdf => CoverLetterCompressedBytes > 0 || (CoverLetter != null && CoverLetter.Length > 0) || !string.IsNullOrWhiteSpace(CoverLetterPath);
        public string FolderDirectory { get; set; } = string.Empty;
        public string Status { get; set; } = "Applied"; // Applied, Sent, Interviewing, Rejected, Rejected/don't reach
        public string? SubmissionDateTime { get; set; }
        [JsonIgnore]
        public string? JobDescription { get; set; }
        public int JobDescriptionCompressedBytes { get; set; }
        public bool HasJobDescription => JobDescriptionCompressedBytes > 0 || !string.IsNullOrWhiteSpace(JobDescription) || !string.IsNullOrWhiteSpace(JobDescriptionPath) || !string.IsNullOrWhiteSpace(RawJobDescription);
        public string? JobDescriptionPath { get; set; }
        public string? SourceUrl { get; set; }
        [JsonIgnore]
        public string? RawJobDescription { get; set; }
        public string CreatedAt { get; set; } = string.Empty;
    }

    public class LearnedProfileRecord
    {
        public int Id { get; set; }
        public string ProfileJson { get; set; } = string.Empty;
        public string? MasterCvPath { get; set; }
        public string? CoverLetterTemplatePath { get; set; }
        public string LastUpdated { get; set; } = string.Empty;
    }

    public class ProcessingMetricRecord
    {
        public int Id { get; set; }
        public int? ApplicationId { get; set; }
        public string Timestamp { get; set; } = string.Empty;
        public string? Source { get; set; }
        public string? Company { get; set; }
        public string? Position { get; set; }
        public bool Success { get; set; }
        public string? ErrorCode { get; set; }
        public string? ModelName { get; set; }
        public int InputChars { get; set; }
        public long ExtractMs { get; set; }
        public long ValidateMs { get; set; }
        public long TailorMs { get; set; }
        public long RenderAndSaveMs { get; set; }
        public long TotalMs { get; set; }
        public int JdRawBytes { get; set; }
        public int JdCompressedBytes { get; set; }
        public int CvRawBytes { get; set; }
        public int CvCompressedBytes { get; set; }
        public int CoverLetterRawBytes { get; set; }
        public int CoverLetterCompressedBytes { get; set; }
    }

    public class ProcessingMetricsSummary
    {
        public int TotalRuns { get; set; }
        public int SuccessCount { get; set; }
        public int RejectedOrFailedCount { get; set; }
        public double AvgTotalMs { get; set; }
        public double AvgExtractMs { get; set; }
        public double AvgValidateMs { get; set; }
        public double AvgTailorMs { get; set; }
        public double AvgRenderAndSaveMs { get; set; }
        public long MaxTotalMs { get; set; }
        public Dictionary<string, int> ErrorBreakdown { get; set; } = new();
    }
}
