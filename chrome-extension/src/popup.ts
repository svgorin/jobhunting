import { AgentStatusResponse, JobApplication, PostJobResponse, StoredCaptureError } from "./types";

const API_BASE = "http://localhost:5005";
const LAST_ERROR_STORAGE_KEY = "lastCaptureError";

class PopupController {
  private statusBadge = document.getElementById("connectionStatus") as HTMLElement;
  private profileBadge = document.getElementById("profileBadge") as HTMLElement;
  private captureBtn = document.getElementById("captureBtn") as HTMLButtonElement;
  private refreshBtn = document.getElementById("refreshBtn") as HTMLButtonElement;
  private tableBody = document.getElementById("tableBody") as HTMLTableSectionElement;
  private summaryText = document.getElementById("summaryText") as HTMLElement;
  private toast = document.getElementById("toast") as HTMLElement;

  private errorBanner = document.getElementById("errorBanner") as HTMLElement;
  private errorBannerIcon = document.getElementById("errorBannerIcon") as HTMLElement;
  private errorBannerTitle = document.getElementById("errorBannerTitle") as HTMLElement;
  private errorBannerCode = document.getElementById("errorBannerCode") as HTMLElement;
  private errorBannerTarget = document.getElementById("errorBannerTarget") as HTMLElement;
  private errorBannerBody = document.getElementById("errorBannerBody") as HTMLElement;
  private dismissErrorBtn = document.getElementById("dismissErrorBtn") as HTMLButtonElement;

  private applications: JobApplication[] = [];
  private toastTimeout: number | null = null;

  constructor() {
    this.initEventListeners();
    this.restoreLastError();
    this.loadApplications();
    this.checkHealth();
  }

  private initEventListeners(): void {
    this.refreshBtn.addEventListener("click", () => this.loadApplications());
    this.captureBtn.addEventListener("click", () => this.captureActiveTab());
    this.dismissErrorBtn.addEventListener("click", () => this.clearErrorBanner());
  }

  private showToast(message: string, type: "success" | "error" | "info" = "info"): void {
    if (this.toastTimeout !== null) {
      window.clearTimeout(this.toastTimeout);
    }
    this.toast.textContent = message;
    this.toast.className = `toast ${type}`;
    this.toastTimeout = window.setTimeout(() => {
      this.toast.className = "toast hidden";
      this.toastTimeout = null;
    }, type === "error" ? 7000 : 4500);
  }

  private async restoreLastError(): Promise<void> {
    try {
      const stored = await chrome.storage.local.get(LAST_ERROR_STORAGE_KEY);
      const lastErr = stored?.[LAST_ERROR_STORAGE_KEY] as StoredCaptureError | undefined;
      if (lastErr) {
        this.showErrorBanner(lastErr);
      }
    } catch {
      // Ignore storage errors if unavailable
    }
  }

  private async clearErrorBanner(): Promise<void> {
    this.errorBanner.className = "error-banner hidden";
    this.errorBannerBody.innerHTML = "";
    try {
      await chrome.storage.local.remove(LAST_ERROR_STORAGE_KEY);
    } catch {
      // ignore
    }
  }

  private formatCategoryLabel(category: string): string {
    switch (category.toLowerCase()) {
      case "location_and_commute":
        return "Location & Commute";
      case "workplace_language":
        return "Workplace Language";
      case "legal_non_compete":
        return "Legal Non-Compete";
      default:
        return category.replace(/_/g, " ");
    }
  }

  private showErrorBanner(err: StoredCaptureError): void {
    const violations = err.restrictionViolations ?? [];
    const missingReqs = err.missingRequirements ?? [];
    const missingFields = err.missingFields ?? [];

    let icon = "❌";
    let title = "Agent Error";
    let severityClass = "";

    if (violations.length > 0 && missingReqs.length > 0) {
      icon = "🚫";
      title = "Rejected: Restriction Violation & Missing Skills";
    } else if (violations.length > 0) {
      icon = "🚫";
      title = "Rejected: Hard Restriction Violation";
    } else if (missingReqs.length > 0) {
      icon = "⚠️";
      title = "Rejected: Missing Required Skills / Requirements";
      severityClass = "severity-warning";
    } else if (err.isDuplicate || err.errorCode === "DUPLICATE_APPLICATION") {
      icon = "🔁";
      title = "Duplicate Job Application";
      severityClass = "severity-info";
    } else if (missingFields.length > 0 || err.errorCode === "MISSING_JD_FIELDS") {
      icon = "📋";
      title = "Missing Required JD Fields";
      severityClass = "severity-warning";
    } else if (err.errorCode === "CONNECTION_FAILED") {
      icon = "🔌";
      title = "Agent Connection Failed";
    }

    this.errorBanner.className = `error-banner ${severityClass}`.trim();
    this.errorBannerIcon.textContent = icon;
    this.errorBannerTitle.textContent = title;
    const statusSuffix = err.httpStatus ? `HTTP ${err.httpStatus} · ` : "";
    this.errorBannerCode.textContent = `${statusSuffix}${err.errorCode || "ERROR"}`;

    if (err.company || err.position || err.location) {
      const parts = [err.company, err.position, err.location].filter(Boolean);
      this.errorBannerTarget.textContent = `Target: ${parts.join(" — ")}`;
      this.errorBannerTarget.className = "error-banner-target";
    } else {
      this.errorBannerTarget.className = "error-banner-target hidden";
    }

    const htmlParts: string[] = [];

    if (violations.length > 0) {
      htmlParts.push(`<div class="error-section-heading">Violated Restrictions (${violations.length})</div>`);
      htmlParts.push('<ul class="error-list">');
      for (const v of violations) {
        const cat = this.formatCategoryLabel(v.category || "restriction");
        const rule = v.rule ? `<strong>${this.escapeHtml(v.rule)}</strong>` : "";
        htmlParts.push(`
          <li>
            <span class="error-chip">${this.escapeHtml(cat)}</span>${rule}
            <span class="error-item-detail">${this.escapeHtml(v.detail || "")}</span>
          </li>`);
      }
      htmlParts.push("</ul>");
    }

    if (missingReqs.length > 0) {
      htmlParts.push(`<div class="error-section-heading">Missing Required Skills / Requirements (${missingReqs.length})</div>`);
      htmlParts.push('<ul class="error-list">');
      for (const m of missingReqs) {
        const typeLabel = m.type || "skill";
        htmlParts.push(`
          <li>
            <span class="error-chip skill-chip">${this.escapeHtml(typeLabel)}</span>
            <strong>${this.escapeHtml(m.item)}</strong>
            ${m.detail ? `<span class="error-item-detail">${this.escapeHtml(m.detail)}</span>` : ""}
          </li>`);
      }
      htmlParts.push("</ul>");
    }

    if (missingFields.length > 0) {
      htmlParts.push(`<div class="error-section-heading">Missing Job Description Fields</div>`);
      htmlParts.push(
        `<div class="error-item-detail">${this.escapeHtml(err.error || `Missing: ${missingFields.join(", ")}`)}</div>`
      );
    }

    if (violations.length === 0 && missingReqs.length === 0 && missingFields.length === 0) {
      const dupSuffix = err.existingRecordId ? ` (Existing Record #${err.existingRecordId})` : "";
      htmlParts.push(`<div class="error-item-detail">${this.escapeHtml((err.error || "Request failed.") + dupSuffix)}</div>`);
    }

    this.errorBannerBody.innerHTML = htmlParts.join("");
  }

  private async parseApiResponse(res: Response): Promise<PostJobResponse> {
    const rawText = await res.text();
    if (!rawText) {
      return {
        success: false,
        errorCode: `HTTP_${res.status}`,
        error: `Agent returned HTTP ${res.status} ${res.statusText || ""}`.trim(),
      };
    }
    try {
      const parsed = JSON.parse(rawText);
      if (typeof parsed === "object" && parsed !== null) {
        return {
          ...parsed,
          success: Boolean(parsed.success),
          error: parsed.error || parsed.detail || parsed.title || undefined,
        };
      }
      return { success: false, errorCode: `HTTP_${res.status}`, error: String(parsed) };
    } catch {
      return {
        success: false,
        errorCode: `HTTP_${res.status}`,
        error: rawText.slice(0, 400),
      };
    }
  }

  private async checkHealth(): Promise<boolean> {
    try {
      const res = await fetch(`${API_BASE}/api/status`);
      if (res.ok) {
        const statusData: AgentStatusResponse = await res.json();
        this.statusBadge.textContent = "Agent Online";
        this.statusBadge.className = "status-badge online";

        if (statusData.activeProfileVersion || statusData.activeProfileFile) {
          const label = statusData.activeProfileVersion || statusData.activeProfileFile || "";
          this.profileBadge.textContent = `Profile ${label}`;
          this.profileBadge.title = `Active profile: ${statusData.activeProfileFile || label}${statusData.isWatching ? " (watching folder)" : ""}`;
          this.profileBadge.className = "profile-badge";
        } else {
          this.profileBadge.className = "profile-badge hidden";
        }
        return true;
      }
    } catch {
      // offline
    }
    this.statusBadge.textContent = "Agent Offline";
    this.statusBadge.className = "status-badge offline";
    this.profileBadge.className = "profile-badge hidden";
    return false;
  }

  public async loadApplications(): Promise<void> {
    this.refreshBtn.disabled = true;
    try {
      const res = await fetch(`${API_BASE}/api/applications`);
      if (!res.ok) {
        const errData = await this.parseApiResponse(res);
        throw new Error(errData.error || `HTTP ${res.status}`);
      }

      this.applications = await res.json();
      this.renderTable();
      await this.checkHealth();
    } catch (err: any) {
      this.renderError(
        `Could not connect to Agent at http://localhost:5005. Is JobHuntingAgent running? (${err?.message || "Connection error"})`
      );
      this.statusBadge.textContent = "Agent Offline";
      this.statusBadge.className = "status-badge offline";
      this.profileBadge.className = "profile-badge hidden";
    } finally {
      this.refreshBtn.disabled = false;
    }
  }

  private renderTable(): void {
    if (!this.applications || this.applications.length === 0) {
      this.tableBody.innerHTML = `
        <tr>
          <td colspan="5" class="placeholder-row">
            No job applications recorded yet. Click <strong>"Capture Active Tab"</strong> while on a job post!
          </td>
        </tr>`;
      this.summaryText.textContent = "0 applications";
      return;
    }

    this.summaryText.textContent = `${this.applications.length} application${this.applications.length > 1 ? "s" : ""}`;
    this.tableBody.innerHTML = "";

    for (const app of this.applications) {
      const tr = document.createElement("tr");

      // Company & Position
      const tdCompany = document.createElement("td");
      tdCompany.innerHTML = `
        <div class="company-title">${this.escapeHtml(app.company)}</div>
        <div class="position-sub">${this.escapeHtml(app.position)} ${app.location ? `• ${this.escapeHtml(app.location)}` : ""}</div>
      `;

      // Date
      const tdDate = document.createElement("td");
      tdDate.innerHTML = `<span class="date-text">${this.escapeHtml(app.dateGenerated || app.createdAt || "")}</span>`;

      // CV Download
      const tdCv = document.createElement("td");
      if (app.cvPath) {
        const cvLink = document.createElement("a");
        cvLink.className = "download-link";
        cvLink.href = `${API_BASE}/api/files/download?path=${encodeURIComponent(app.cvPath)}`;
        cvLink.title = app.cvFileName || "Download Tailored CV PDF";
        cvLink.innerHTML = "📄 CV PDF";
        cvLink.target = "_blank";
        tdCv.appendChild(cvLink);
      } else {
        tdCv.innerHTML = '<span class="date-text">-</span>';
      }

      // Cover Letter Download
      const tdCl = document.createElement("td");
      if (app.coverLetterPath) {
        const clLink = document.createElement("a");
        clLink.className = "download-link";
        clLink.href = `${API_BASE}/api/files/download?path=${encodeURIComponent(app.coverLetterPath)}`;
        clLink.title = app.coverLetterFileName || "Download Cover Letter PDF";
        clLink.innerHTML = "✉️ Cover Letter";
        clLink.target = "_blank";
        tdCl.appendChild(clLink);
      } else {
        tdCl.innerHTML = '<span class="date-text">-</span>';
      }

      // Status / Mark as Sent Button
      const tdStatus = document.createElement("td");
      const isSent = app.status?.toLowerCase() === "sent" || !!app.submissionDateTime;

      if (isSent) {
        const dateStr = app.submissionDateTime ? app.submissionDateTime.substring(0, 16) : "Sent";
        tdStatus.innerHTML = `
          <span class="sent-tag">✓ Sent</span>
          <div class="sent-sub">${this.escapeHtml(dateStr)}</div>
        `;
      } else {
        const btnSent = document.createElement("button");
        btnSent.className = "btn btn-sm btn-sent";
        btnSent.textContent = "Mark as Sent";
        btnSent.addEventListener("click", () => this.markAsSent(app.id, btnSent, tdStatus));
        tdStatus.appendChild(btnSent);
      }

      tr.appendChild(tdCompany);
      tr.appendChild(tdDate);
      tr.appendChild(tdCv);
      tr.appendChild(tdCl);
      tr.appendChild(tdStatus);

      this.tableBody.appendChild(tr);
    }
  }

  private async markAsSent(appId: number, button: HTMLButtonElement, container: HTMLElement): Promise<void> {
    button.disabled = true;
    button.textContent = "Saving...";

    try {
      const nowStr = new Date().toISOString().replace("T", " ").substring(0, 19);
      const res = await fetch(
        `${API_BASE}/api/applications/${appId}/status?status=Sent&submissionDate=${encodeURIComponent(nowStr)}`,
        { method: "PATCH" }
      );

      if (!res.ok) {
        const errData = await this.parseApiResponse(res);
        throw new Error(errData.error || `HTTP ${res.status}`);
      }

      this.showToast("Marked application as Sent!", "success");
      container.innerHTML = `
        <span class="sent-tag">✓ Sent</span>
        <div class="sent-sub">${nowStr.substring(0, 16)}</div>
      `;

      const item = this.applications.find((a) => a.id === appId);
      if (item) {
        item.status = "Sent";
        item.submissionDateTime = nowStr;
      }
    } catch (err: any) {
      button.disabled = false;
      button.textContent = "Mark as Sent";
      const message = err?.message || "Unknown error";
      this.showToast(`Failed to update status: ${message}`, "error");
      this.showErrorBanner({
        errorCode: "STATUS_UPDATE_FAILED",
        error: `Failed to update status for application #${appId}: ${message}`,
        timestamp: new Date().toISOString(),
      });
    }
  }

  private async captureActiveTab(): Promise<void> {
    this.captureBtn.disabled = true;
    this.captureBtn.textContent = "⏳ Capturing...";
    await this.clearErrorBanner();

    try {
      const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
      if (!tab?.id) {
        throw new Error("No active browser tab found.");
      }

      let response: { text: string; url: string; title: string };
      try {
        response = await chrome.tabs.sendMessage(tab.id, { action: "EXTRACT_JD" });
      } catch {
        await chrome.scripting.executeScript({
          target: { tabId: tab.id },
          files: ["content.js"],
        });
        response = await chrome.tabs.sendMessage(tab.id, { action: "EXTRACT_JD" });
      }

      if (!response || !response.text || response.text.trim().length < 50) {
        throw new Error(
          "Could not extract job description from active tab. Please highlight the text or open a job post."
        );
      }

      this.showToast("Validating restrictions & generating tailored CV with Agent...", "info");

      const res = await fetch(`${API_BASE}/api/job-description`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          content: response.text,
          sourceUrl: response.url,
        }),
      });

      const data = await this.parseApiResponse(res);

      if (res.ok && data.success) {
        await this.clearErrorBanner();
        this.showToast(`Success! Tailored documents created for ${data.company} - ${data.position}`, "success");
        await this.loadApplications();
      } else {
        const storedErr: StoredCaptureError = {
          httpStatus: res.status,
          errorCode: data.errorCode || (data.isDuplicate ? "DUPLICATE_APPLICATION" : `HTTP_${res.status}`),
          error: data.error || (data.isDuplicate ? "Duplicate application detected!" : "Agent processing failed."),
          company: data.company,
          position: data.position,
          location: data.location,
          isDuplicate: data.isDuplicate,
          existingRecordId: data.existingRecordId,
          missingFields: data.missingFields,
          restrictionViolations: data.restrictionViolations,
          missingRequirements: data.missingRequirements,
          timestamp: new Date().toISOString(),
        };

        try {
          await chrome.storage.local.set({ [LAST_ERROR_STORAGE_KEY]: storedErr });
        } catch {
          // ignore
        }

        this.showErrorBanner(storedErr);

        const shortToast =
          storedErr.restrictionViolations && storedErr.restrictionViolations.length > 0
            ? `Rejected: ${storedErr.restrictionViolations.length} restriction violation(s) — see details below.`
            : storedErr.missingRequirements && storedErr.missingRequirements.length > 0
              ? `Rejected: ${storedErr.missingRequirements.length} missing required skill(s) — see details below.`
              : storedErr.error;
        this.showToast(shortToast, "error");
      }
    } catch (err: any) {
      const message = err?.message || String(err);
      const storedErr: StoredCaptureError = {
        errorCode: message.toLowerCase().includes("fetch") ? "CONNECTION_FAILED" : "CAPTURE_ERROR",
        error: message,
        timestamp: new Date().toISOString(),
      };
      this.showErrorBanner(storedErr);
      this.showToast(message, "error");
    } finally {
      this.captureBtn.disabled = false;
      this.captureBtn.textContent = "📥 Capture Active Tab";
    }
  }

  private renderError(message: string): void {
    this.tableBody.innerHTML = `
      <tr>
        <td colspan="5" class="placeholder-row" style="color: #f87171;">
          ⚠️ ${this.escapeHtml(message)}
        </td>
      </tr>`;
  }

  private escapeHtml(str: string): string {
    return str
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#039;");
  }
}

document.addEventListener("DOMContentLoaded", () => {
  new PopupController();
});
