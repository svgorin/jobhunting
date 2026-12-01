using System;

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
        public string CoverLetterFileName { get; set; } = string.Empty;
        public string CoverLetterPath { get; set; } = string.Empty;
        public string FolderDirectory { get; set; } = string.Empty;
        public string Status { get; set; } = "Applied"; // Applied, Interviewing, Rejected
        public string? SubmissionDateTime { get; set; }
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
}
