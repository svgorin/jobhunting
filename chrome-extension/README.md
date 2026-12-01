# Job Hunting Agent - Chrome Extension

Manifest V3 Chrome Extension built in TypeScript using **Bun** that integrates with the local .NET Core Job Hunting Agent (`http://localhost:5005`).

---

## Features

1. **Popup Window Application Grid**:
   - **Company & Position**: Shows company name, role, and location.
   - **Date**: Shows date generated.
   - **CV Download**: Direct link/download to the generated tailored CV PDF.
   - **Cover Letter Download**: Direct link/download to the generated tailored Cover Letter PDF.
   - **"Mark as Sent" Button**: Updates the application status in SQLite to `Sent` and records the current timestamp (`submissionDateTime`).
   - **Active Tab Capture Button**: One-click capture directly from popup window header.
   - **Connection Status**: Real-time indicator of whether the agent on `http://localhost:5005` is online.

2. **Browser Context Menu Command ("Capture")**:
   - Right-click anywhere on a LinkedIn or job board page (or select a text block) and click **"Capture Job Description & Send to Agent"**.
   - Sends the job description directly to the agent's `/api/job-description` endpoint.
   - Displays Chrome desktop notifications on progress, duplicate warnings, or success.

---

## Prerequisites

- **Bun** (Installed; run `bun --version`)
- **.NET Agent** running on `http://localhost:5005`

---

## Build Instructions

```bash
cd D:\prj\Jobhunting\chrome-extension
bun run build
```

To watch for file changes during development:
```bash
bun run watch
```

The output bundle is generated inside `D:\prj\Jobhunting\chrome-extension\dist`.

---

## Loading into Google Chrome

1. Open Chrome and navigate to `chrome://extensions/`.
2. Enable **Developer mode** toggle in the top-right corner.
3. Click **Load unpacked**.
4. Select the `D:\prj\Jobhunting\chrome-extension\dist` folder.
