using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace JobHuntingAgent.Database
{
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
                    CoverLetterFileName TEXT NOT NULL,
                    CoverLetterPath TEXT NOT NULL,
                    FolderDirectory TEXT NOT NULL,
                    Status TEXT NOT NULL DEFAULT 'Applied',
                    SubmissionDateTime TEXT,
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
            ";

            using var cmd = new SqliteCommand(createTablesSql, connection);
            cmd.ExecuteNonQuery();
        }

        public (bool IsDuplicate, JobApplicationRecord? ExistingRecord) CheckDuplicate(string jobHash, string company, string position)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            // Check exact hash match
            string query = @"
                SELECT Id, JobHash, Company, Position, Location, Recruiter, DateGenerated,
                       CvFileName, CvPath, CoverLetterFileName, CoverLetterPath, FolderDirectory,
                       Status, SubmissionDateTime, RawJobDescription, CreatedAt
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
                var record = ReadRecord(reader);
                return (true, record);
            }

            return (false, null);
        }

        public int SaveApplication(JobApplicationRecord record)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string insertSql = @"
                INSERT INTO JobApplications (
                    JobHash, Company, Position, Location, Recruiter, DateGenerated,
                    CvFileName, CvPath, CoverLetterFileName, CoverLetterPath, FolderDirectory,
                    Status, SubmissionDateTime, RawJobDescription, CreatedAt
                ) VALUES (
                    @JobHash, @Company, @Position, @Location, @Recruiter, @DateGenerated,
                    @CvFileName, @CvPath, @CoverLetterFileName, @CoverLetterPath, @FolderDirectory,
                    @Status, @SubmissionDateTime, @RawJobDescription, @CreatedAt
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
            cmd.Parameters.AddWithValue("@CoverLetterFileName", record.CoverLetterFileName);
            cmd.Parameters.AddWithValue("@CoverLetterPath", record.CoverLetterPath);
            cmd.Parameters.AddWithValue("@FolderDirectory", record.FolderDirectory);
            cmd.Parameters.AddWithValue("@Status", record.Status);
            cmd.Parameters.AddWithValue("@SubmissionDateTime", (object?)record.SubmissionDateTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@RawJobDescription", (object?)record.RawJobDescription ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedAt", record.CreatedAt);

            record.Id = Convert.ToInt32(cmd.ExecuteScalar());
            return record.Id;
        }

        public List<JobApplicationRecord> GetApplications()
        {
            var list = new List<JobApplicationRecord>();
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            string query = @"
                SELECT Id, JobHash, Company, Position, Location, Recruiter, DateGenerated,
                       CvFileName, CvPath, CoverLetterFileName, CoverLetterPath, FolderDirectory,
                       Status, SubmissionDateTime, RawJobDescription, CreatedAt
                FROM JobApplications
                ORDER BY Id DESC";

            using var cmd = new SqliteCommand(query, connection);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadRecord(reader));
            }

            return list;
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

        private static JobApplicationRecord ReadRecord(SqliteDataReader reader)
        {
            return new JobApplicationRecord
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
                RawJobDescription = reader.IsDBNull(14) ? null : reader.GetString(14),
                CreatedAt = reader.GetString(15)
            };
        }
    }
}
