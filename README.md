# JobHuntingAgent (.NET 9 Console Agent)

An agentic AI assistant built in .NET Core (.NET 9) that automates job application preparation from LinkedIn or any other job portal. The agent reads raw text or full HTML job postings, extracts key company and role metadata, tailors master CVs and modular bricks, crafts personalized cover letters, generates executive-grade PDF and Markdown files, and tracks applications in an SQLite database.

---

## Key Features

1. **Active Work Folder Integration (`G:\My Drive\Job\2026`)**:
   - Scans and learns from existing CVs (`.docx`, `.pdf`, `.md`), cover letters, and modular narrative bricks (`00_Master\master_cv_bricks_business_customer_operations.md`).
   - Generates application dossiers in designated subfolders: `{Company}_{Position}_{date dd-mm-yyyy}`.

2. **MCP-Style Direct Tool Interaction**:
   - The agent provides in-process MCP tool actions directly to Google Gemini (`Google.GenAI` SDK):
     - `list_files`: discovers existing workspace CVs, building blocks, and templates.
     - `read_file`: extracts text from Word documents (`.docx` via `DocumentFormat.OpenXml`), PDFs (`.pdf` via `PdfPig`), and Markdown/HTML/text.
   - The model iteratively requests documents, learns the candidate's core background, and synthesizes a reusable master profile.

3. **Job Description Processing & Tailoring**:
   - Accepts text-only or full HTML dumps (such as LinkedIn JD pages).
   - Extracts Company Name, Position Title, Location, and Recruiter Name.
   - Tailors CV summaries, competency bullets, and experience achievements to the specific JD in a natural, human manner.
   - Crafts a tailored, compelling cover letter aligned with company challenges.

4. **Robust Validation & Error Handling**:
   - **Missing Required Fields**: Returns an explicit error listing any missing mandatory fields (e.g. Company name, Position title).
   - **Duplicate Detection**: Computes normalized SHA-256 content hashes and checks existing SQLite entries, returning an error blaming duplication if already processed.

5. **Executive PDF Generation (`QuestPDF`)**:
   - Renders styled, professional A4 PDFs:
     - `CV_{Company}_{Position}.pdf`
     - `CoverLetter_{Company}_{Position}.pdf`
   - Also outputs clean Markdown files (`.md`) and raw text dumps (`JobDescription.txt`).

6. **SQLite Application Tracking (`jobhunting.db`)**:
   - Automatically stores application metadata: Company, Position, Location, Recruiter, Date Generated, CV Path, Cover Letter Path, Status (`Applied`, `Interviewing`, `Rejected`), and Submission Date/Time.

7. **REST Web API for Chrome Extension Posting**:
   - Hosted in-process via ASP.NET Core Kestrel (default port `5005`).
   - Endpoint: `POST http://localhost:5005/api/job-description` (accepts JSON `{ "content": "...", "sourceUrl": "..." }` or raw HTML/text).
   - Allows instant submission directly from browser extensions.

---

## Configuration

Settings are configured in `appsettings.json`:

```json
{
  "Gemini": {
    "ApiKey": "",
    "ModelName": "gemini-3.8-flash",
    "BaseUrl": "https://generativelanguage.googleapis.com"
  },
  "WorkDirectory": "G:\\My Drive\\Job\\2026",
  "Server": {
    "Port": 5005
  },
  "Database": {
    "ConnectionString": "Data Source=jobhunting.db"
  }
}
```

*Note: The Gemini API Key is automatically resolved from environment variables (`GEMINI_API_KEY`) or from `D:\prj\FancyApp\appsettings.json`.*

---

## CLI Usage

### 1. Process a Job Description File
```bash
# Process LinkedIn JD file
dotnet run -- "D:\prj\Jobhunting\linkedin JD"

# Or specify a different work directory
dotnet run -- "linkedin JD" --dir "G:\My Drive\Job\2026"
```

### 2. Isolated Workspace Learning
```bash
# Force re-scan and learn from master CVs, modular bricks, and templates
dotnet run -- --scan
```

### 3. Interactive Mode & REST Server
```bash
# Launches background REST server on port 5005 and opens the interactive prompt
dotnet run
```

Interactive commands:
- `<file_path>`: Process a job description file.
- `scan`: Re-scan work folder and refresh learned profile.
- `list`: Show recorded applications in the database.
- `status <id> <Applied|Interviewing|Rejected>`: Update status of an application.
- `help`: Show available commands.
- `exit`: Shut down the server and exit.

---

## REST API Specification

### 1. Post Job Description (Chrome Extension)
- **URL**: `POST http://localhost:5005/api/job-description`
- **Sample Scripts**:
  - [`post_jd_sample.bat`](file:///D:/prj/Jobhunting/post_jd_sample.bat): Checks server health, posts JD file (`linkedin JD` or custom file), and lists applications.
  - [`post_jd_json_sample.bat`](file:///D:/prj/Jobhunting/post_jd_json_sample.bat): Demonstrates posting a structured JSON payload directly.
- **Headers**: `Content-Type: application/json` or `text/plain`
- **Body**:
  ```json
  {
    "content": "Raw job description text or full LinkedIn HTML...",
    "sourceUrl": "https://www.linkedin.com/jobs/view/...",
    "fileName": "optional_name.txt"
  }
  ```
- **Success Response (200 OK)**:
  ```json
  {
    "success": true,
    "applicationId": 1,
    "company": "Houzz",
    "position": "Senior Full Stack Software Engineer - Payments",
    "location": "Israel (Remote)",
    "recruiter": null,
    "dateGenerated": "11-11-2026",
    "folder": "G:\\My Drive\\Job\\2026\\Houzz_Senior_Full_Stack_Software_Engineer_-_Payments_11-11-2026",
    "cvPdf": "...\\CV_Houzz_Senior_Full_Stack_Software_Engineer_-_Payments.pdf",
    "coverLetterPdf": "...\\CoverLetter_Houzz_Senior_Full_Stack_Software_Engineer_-_Payments.pdf",
    "status": "Applied",
    "submissionDateTime": "2026-11-11 23:02:14"
  }
  ```
- **Error Response - Missing Fields (400 Bad Request)**:
  ```json
  {
    "success": false,
    "error": "Required fields could not be extracted from job description. Missing: [company name, position title].",
    "missingFields": ["company name", "position title"]
  }
  ```
- **Error Response - Duplicate (409 Conflict)**:
  ```json
  {
    "success": false,
    "isDuplicate": true,
    "error": "Duplicate job description detected! A job for 'Houzz' - 'Senior Full Stack Software Engineer - Payments' was already processed on 11-11-2026 (ID: 1).",
    "existingRecordId": 1,
    "company": "Houzz",
    "position": "Senior Full Stack Software Engineer - Payments"
  }
  ```

### 2. List Applications
- **URL**: `GET http://localhost:5005/api/applications`

### 3. Update Application Status
- **URL**: `PATCH http://localhost:5005/api/applications/{id}/status?status=Interviewing`

### 4. Health & Status
- **URL**: `GET http://localhost:5005/api/status`
