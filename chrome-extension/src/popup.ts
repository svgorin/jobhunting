import { buildClosedJobErrorMessage, detectClosedJobText } from "./closedJob";
import {
  COMPANY_FILTER_DEBOUNCE_MS,
  createDebouncedHandler,
  DebouncedHandler,
  filterApplicationsByCompany,
} from "./filter";
import {
  AgentStatusResponse,
  ExtractedPageJd,
  JobApplication,
  JobDescriptionResponse,
  PostJobResponse,
  StoredCaptureError,
} from "./types";

const API_BASE = "http://localhost:5005";
const LAST_ERROR_STORAGE_KEY = "lastCaptureError";
const STATUS_REJECTED_DO_NOT_REACH = "Rejected/don't reach";
const TAB_EXTRACT_TIMEOUT_MS = 5000;
const AGENT_REQUEST_TIMEOUT_MS = 90000;

function isRejectedDoNotReach(status?: string | null): boolean {
  if (!status) return false;
  const s = status.trim().toLowerCase();
  return (
    s === STATUS_REJECTED_DO_NOT_REACH.toLowerCase() ||
    s.includes("don't reach") ||
    s.includes("dont reach") ||
    s.includes("do not reach")
  );
}

class PopupController {
  private statusBadge = document.getElementById("connectionStatus") as HTMLElement;
  private profileBadge = document.getElementById("profileBadge") as HTMLElement;
  private captureBtn = document.getElementById("captureBtn") as HTMLButtonElement;
  private togglePasteBtn = document.getElementById("togglePasteBtn") as HTMLButtonElement;
  private refreshBtn = document.getElementById("refreshBtn") as HTMLButtonElement;
  private tableBody = document.getElementById("tableBody") as HTMLTableSectionElement;
  private companyFilterInput = document.getElementById("companyFilterInput") as HTMLInputElement;
  private clearCompanyFilterBtn = document.getElementById("clearCompanyFilterBtn") as HTMLButtonElement;
  private summaryText = document.getElementById("summaryText") as HTMLElement;
  private toast = document.getElementById("toast") as HTMLElement;

  private pastePanel = document.getElementById("pastePanel") as HTMLElement;
  private pasteJdInput = document.getElementById("pasteJdInput") as HTMLTextAreaElement;
  private pasteSourceInput = document.getElementById("pasteSourceInput") as HTMLInputElement;
  private readClipboardBtn = document.getElementById("readClipboardBtn") as HTMLButtonElement;
  private closePasteBtn = document.getElementById("closePasteBtn") as HTMLButtonElement;
  private clearPasteBtn = document.getElementById("clearPasteBtn") as HTMLButtonElement;
  private submitPasteBtn = document.getElementById("submitPasteBtn") as HTMLButtonElement;

  private errorBanner = document.getElementById("errorBanner") as HTMLElement;
  private errorBannerIcon = document.getElementById("errorBannerIcon") as HTMLElement;
  private errorBannerTitle = document.getElementById("errorBannerTitle") as HTMLElement;
  private errorBannerCode = document.getElementById("errorBannerCode") as HTMLElement;
  private errorBannerTarget = document.getElementById("errorBannerTarget") as HTMLElement;
  private errorBannerBody = document.getElementById("errorBannerBody") as HTMLElement;
  private dismissErrorBtn = document.getElementById("dismissErrorBtn") as HTMLButtonElement;

  private jdModal = document.getElementById("jdModal") as HTMLElement;
  private jdModalTitle = document.getElementById("jdModalTitle") as HTMLElement;
  private jdModalMeta = document.getElementById("jdModalMeta") as HTMLElement;
  private jdModalContent = document.getElementById("jdModalContent") as HTMLElement;
  private jdModalCloseBtn = document.getElementById("jdModalCloseBtn") as HTMLButtonElement;
  private jdModalCopyBtn = document.getElementById("jdModalCopyBtn") as HTMLButtonElement;
  private jdModalExportBtn = document.getElementById("jdModalExportBtn") as HTMLAnchorElement;
  private jdModalSourceLink = document.getElementById("jdModalSourceLink") as HTMLAnchorElement;

  private applications: JobApplication[] = [];
  private companyFilterQuery = "";
  private hasLoadError = false;
  private debouncedCompanyFilter: DebouncedHandler<[string]>;
  private toastTimeout: number | null = null;
  private activeModalJdText = "";

  constructor() {
    this.debouncedCompanyFilter = createDebouncedHandler((rawValue: string) => {
      this.applyCompanyFilter(rawValue);
    }, COMPANY_FILTER_DEBOUNCE_MS);
    this.initEventListeners();
    this.restoreLastError();
    this.loadApplications();
    this.checkHealth();
  }

  private initEventListeners(): void {
    this.refreshBtn.addEventListener("click", () => this.loadApplications());
    this.captureBtn.addEventListener("click", () => this.captureActiveTab());
    this.dismissErrorBtn.addEventListener("click", () => this.clearErrorBanner());

    this.companyFilterInput.addEventListener("input", () => {
      const rawValue = this.companyFilterInput.value;
      this.clearCompanyFilterBtn.classList.toggle("hidden", rawValue.length === 0);
      this.debouncedCompanyFilter(rawValue);
    });
    this.companyFilterInput.addEventListener("keydown", (e) => {
      if (e.key === "Escape" && (this.companyFilterInput.value.length > 0 || this.companyFilterQuery.length > 0)) {
        e.preventDefault();
        this.clearCompanyFilter();
      } else if (e.key === "Enter") {
        e.preventDefault();
        this.debouncedCompanyFilter.flush();
      }
    });
    this.clearCompanyFilterBtn.addEventListener("click", () => this.clearCompanyFilter());

    this.togglePasteBtn.addEventListener("click", () => this.togglePastePanel());
    this.closePasteBtn.addEventListener("click", () => this.pastePanel.classList.add("hidden"));
    this.clearPasteBtn.addEventListener("click", () => {
      this.pasteJdInput.value = "";
      this.pasteSourceInput.value = "";
      this.pasteJdInput.focus();
    });
    this.readClipboardBtn.addEventListener("click", () => this.pasteFromClipboard());
    this.submitPasteBtn.addEventListener("click", () => this.submitPastedJd());
    this.pasteJdInput.addEventListener("keydown", (e) => {
      if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
        e.preventDefault();
        this.submitPastedJd();
      }
    });

    this.jdModalCloseBtn.addEventListener("click", () => this.closeJdModal());
    this.jdModal.addEventListener("click", (e) => {
      if (e.target === this.jdModal) this.closeJdModal();
    });
    document.addEventListener("keydown", (e) => {
      if (e.key === "Escape" && !this.jdModal.classList.contains("hidden")) {
        this.closeJdModal();
      }
    });
    this.jdModalCopyBtn.addEventListener("click", () => this.copyActiveJd());
  }

  private showToast(message: string, type: "success" | "error" | "info" = "info", persistent = false): void {
    if (this.toastTimeout !== null) {
      window.clearTimeout(this.toastTimeout);
      this.toastTimeout = null;
    }
    this.toast.textContent = message;
    this.toast.className = `toast ${type}`;
    if (!persistent) {
      this.toastTimeout = window.setTimeout(() => {
        this.toast.className = "toast hidden";
        this.toastTimeout = null;
      }, type === "error" ? 7000 : 4500);
    }
  }

  private sendMessageWithTimeout<T>(tabId: number, message: unknown, timeoutMs = TAB_EXTRACT_TIMEOUT_MS): Promise<T> {
    return new Promise<T>((resolve, reject) => {
      const timer = window.setTimeout(() => {
        reject(new Error(`Page extraction timed out after ${Math.round(timeoutMs / 1000)}s.`));
      }, timeoutMs);

      chrome.tabs
        .sendMessage(tabId, message)
        .then((res) => {
          window.clearTimeout(timer);
          resolve(res as T);
        })
        .catch((err) => {
          window.clearTimeout(timer);
          reject(err);
        });
    });
  }

  private async fetchWithTimeout(url: string, init: RequestInit, timeoutMs = AGENT_REQUEST_TIMEOUT_MS): Promise<Response> {
    const controller = new AbortController();
    const timer = window.setTimeout(() => controller.abort(), timeoutMs);
    try {
      return await fetch(url, { ...init, signal: controller.signal });
    } catch (err: any) {
      if (err?.name === "AbortError") {
        throw new Error(`Agent request timed out after ${Math.round(timeoutMs / 1000)}s. Check the agent console and try again.`);
      }
      throw err;
    } finally {
      window.clearTimeout(timer);
    }
  }

  private startProgressTicker(button: HTMLButtonElement, baseLabel: string): () => void {
    const startedAt = Date.now();
    button.textContent = `⏳ ${baseLabel} (0s)...`;
    const intervalId = window.setInterval(() => {
      const elapsedSec = Math.floor((Date.now() - startedAt) / 1000);
      button.textContent = `⏳ ${baseLabel} (${elapsedSec}s)...`;
    }, 1000);
    return () => window.clearInterval(intervalId);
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
      case "company_do_not_reach":
        return "Rejected/don't reach";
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

    if (err.errorCode === "COMPANY_REJECTED_DO_NOT_REACH") {
      icon = "🚫";
      title = "Blocked: Company Marked 'Rejected/don't reach'";
    } else if (violations.length > 0 && missingReqs.length > 0) {
      icon = "🚫";
      title = "Rejected: Restriction Violation & Missing Skills";
    } else if (violations.length > 0) {
      icon = "🚫";
      title = "Rejected: Hard Restriction Violation";
    } else if (missingReqs.length > 0) {
      icon = "⚠️";
      title = "Rejected: Missing Required Skills / Requirements";
      severityClass = "severity-warning";
    } else if (err.isClosed || err.errorCode === "JOB_CLOSED") {
      icon = "⛔";
      title = "Rejected: Job No Longer Accepting Applications";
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
      this.hasLoadError = false;
      this.renderTable();
      await this.checkHealth();
    } catch (err: any) {
      this.hasLoadError = true;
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

  private applyCompanyFilter(rawValue: string): void {
    this.companyFilterQuery = rawValue.trim();
    if (!this.hasLoadError) {
      this.renderTable();
    }
  }

  private clearCompanyFilter(): void {
    this.debouncedCompanyFilter.cancel();
    this.companyFilterInput.value = "";
    this.clearCompanyFilterBtn.classList.add("hidden");
    this.companyFilterQuery = "";
    if (!this.hasLoadError) {
      this.renderTable();
    }
    this.companyFilterInput.focus();
  }

  private renderTable(): void {
    if (!this.applications || this.applications.length === 0) {
      this.tableBody.innerHTML = `
        <tr>
          <td colspan="7" class="placeholder-row">
            No job applications recorded yet. Click <strong>"Capture Active Tab"</strong> while on a job post!
          </td>
        </tr>`;
      this.summaryText.textContent = "0 applications";
      return;
    }

    const filteredApplications = filterApplicationsByCompany(this.applications, this.companyFilterQuery);
    const totalCount = this.applications.length;
    const totalLabel = `${totalCount} application${totalCount === 1 ? "" : "s"}`;
    this.summaryText.textContent = this.companyFilterQuery
      ? `Showing ${filteredApplications.length} of ${totalLabel}`
      : totalLabel;
    this.tableBody.innerHTML = "";

    if (filteredApplications.length === 0) {
      const tr = document.createElement("tr");
      const td = document.createElement("td");
      td.colSpan = 7;
      td.className = "placeholder-row";
      td.innerHTML = `No applications matching company "<strong>${this.escapeHtml(this.companyFilterQuery)}</strong>".`;

      const clearBtn = document.createElement("button");
      clearBtn.type = "button";
      clearBtn.className = "filter-empty-clear-btn";
      clearBtn.textContent = "Clear filter";
      clearBtn.addEventListener("click", () => this.clearCompanyFilter());
      td.appendChild(clearBtn);

      tr.appendChild(td);
      this.tableBody.appendChild(tr);
      return;
    }

    for (const app of filteredApplications) {
      const tr = document.createElement("tr");

      // Application ID
      const tdId = document.createElement("td");
      tdId.className = "id-cell";
      tdId.innerHTML = `<span class="app-id-badge">#${this.escapeHtml(String(app.id))}</span>`;

      // Company & Position
      const tdCompany = document.createElement("td");
      tdCompany.innerHTML = `
        <div class="company-title">${this.escapeHtml(app.company)}</div>
        <div class="position-sub">${this.escapeHtml(app.position)} ${app.location ? `• ${this.escapeHtml(app.location)}` : ""}</div>
      `;

      // Date
      const tdDate = document.createElement("td");
      tdDate.innerHTML = `<span class="date-text">${this.escapeHtml(app.dateGenerated || app.createdAt || "")}</span>`;

      // JD Browse & Export (decompressed on demand from SQLite binary BLOB)
      const tdJd = document.createElement("td");
      const hasJd = Boolean(app.hasJobDescription || app.jobDescription || app.rawJobDescription || app.jobDescriptionPath || app.folderDirectory);
      if (hasJd) {
        const actions = document.createElement("div");
        actions.className = "jd-actions";

        const jdSizeLabel = app.jobDescriptionCompressedBytes
          ? ` (${(app.jobDescriptionCompressedBytes / 1024).toFixed(1)} KB compressed in DB)`
          : "";

        const viewBtn = document.createElement("button");
        viewBtn.className = "jd-action-btn";
        viewBtn.type = "button";
        viewBtn.title = `Browse stored Job Description${jdSizeLabel}`;
        viewBtn.textContent = "👁️ View";
        viewBtn.addEventListener("click", () => this.openJdModal(app));

        const exportLink = document.createElement("a");
        exportLink.className = "jd-action-btn";
        exportLink.href = `${API_BASE}/api/applications/${app.id}/jd?download=true`;
        exportLink.title = `Export Job Description (.txt)${jdSizeLabel}`;
        exportLink.textContent = "⬇️";
        exportLink.target = "_blank";

        actions.appendChild(viewBtn);
        actions.appendChild(exportLink);
        tdJd.appendChild(actions);
      } else {
        tdJd.innerHTML = '<span class="date-text">-</span>';
      }

      // CV Download (served decompressed from SQLite binary BLOB)
      const tdCv = document.createElement("td");
      if (app.hasCvPdf || app.cvPath) {
        const cvLink = document.createElement("a");
        cvLink.className = "download-link";
        cvLink.href = `${API_BASE}/api/applications/${app.id}/cv`;
        const sizeLabel = app.cvCompressedBytes ? ` (${(app.cvCompressedBytes / 1024).toFixed(1)} KB compressed in DB)` : "";
        cvLink.title = `${app.cvFileName || "Download Tailored CV PDF"}${sizeLabel}`;
        cvLink.innerHTML = "📄 CV PDF";
        cvLink.target = "_blank";
        tdCv.appendChild(cvLink);
      } else {
        tdCv.innerHTML = '<span class="date-text">-</span>';
      }

      // Cover Letter Download (served decompressed from SQLite binary BLOB)
      const tdCl = document.createElement("td");
      if (app.hasCoverLetterPdf || app.coverLetterPath) {
        const clLink = document.createElement("a");
        clLink.className = "download-link";
        clLink.href = `${API_BASE}/api/applications/${app.id}/cover-letter`;
        const sizeLabel = app.coverLetterCompressedBytes ? ` (${(app.coverLetterCompressedBytes / 1024).toFixed(1)} KB compressed in DB)` : "";
        clLink.title = `${app.coverLetterFileName || "Download Cover Letter PDF"}${sizeLabel}`;
        clLink.innerHTML = "✉️ Cover Letter";
        clLink.target = "_blank";
        tdCl.appendChild(clLink);
      } else {
        tdCl.innerHTML = '<span class="date-text">-</span>';
      }

      // Status / Actions (Mark as Sent, Rejected/don't reach)
      const tdStatus = document.createElement("td");
      this.renderStatusCell(app, tdStatus, tr);

      tr.appendChild(tdId);
      tr.appendChild(tdCompany);
      tr.appendChild(tdDate);
      tr.appendChild(tdJd);
      tr.appendChild(tdCv);
      tr.appendChild(tdCl);
      tr.appendChild(tdStatus);

      this.tableBody.appendChild(tr);
    }
  }

  private async openJdModal(app: JobApplication): Promise<void> {
    this.jdModalTitle.textContent = `${app.company} — ${app.position}`;
    const metaParts = [app.location, app.dateGenerated || app.createdAt, app.recruiter ? `Recruiter: ${app.recruiter}` : null].filter(Boolean);
    this.jdModalMeta.textContent = metaParts.join(" • ");
    this.jdModalExportBtn.href = `${API_BASE}/api/applications/${app.id}/jd?download=true`;
    this.jdModalExportBtn.target = "_blank";

    if (app.sourceUrl && /^https?:\/\//i.test(app.sourceUrl)) {
      this.jdModalSourceLink.href = app.sourceUrl;
      this.jdModalSourceLink.classList.remove("hidden");
    } else {
      this.jdModalSourceLink.classList.add("hidden");
    }

    const immediateText = app.jobDescription || app.rawJobDescription || "";
    this.activeModalJdText = immediateText;
    this.jdModalContent.textContent = immediateText || "Loading full job description...";
    this.jdModal.classList.remove("hidden");

    // Fetch canonical full JD from DB/API endpoint
    try {
      const res = await fetch(`${API_BASE}/api/applications/${app.id}/jd`);
      if (res.ok) {
        const data: JobDescriptionResponse = await res.json();
        if (data.success && data.jobDescription) {
          this.activeModalJdText = data.jobDescription;
          this.jdModalContent.textContent = data.jobDescription;
          if (data.sourceUrl && /^https?:\/\//i.test(data.sourceUrl)) {
            this.jdModalSourceLink.href = data.sourceUrl;
            this.jdModalSourceLink.classList.remove("hidden");
          }
          return;
        }
      }
      if (!immediateText) {
        const errData = await this.parseApiResponse(res);
        this.jdModalContent.textContent = `Could not load job description: ${errData.error || `HTTP ${res.status}`}`;
      }
    } catch (err: any) {
      if (!immediateText) {
        this.jdModalContent.textContent = `Failed to load job description: ${err?.message || err}`;
      }
    }
  }

  private closeJdModal(): void {
    this.jdModal.classList.add("hidden");
  }

  private async copyActiveJd(): Promise<void> {
    if (!this.activeModalJdText) return;
    try {
      await navigator.clipboard.writeText(this.activeModalJdText);
      this.showToast("Job description copied to clipboard!", "success");
    } catch (err: any) {
      this.showToast(`Failed to copy JD: ${err?.message || err}`, "error");
    }
  }

  private renderStatusCell(app: JobApplication, container: HTMLElement, row: HTMLTableRowElement): void {
    container.innerHTML = "";
    const statusWrap = document.createElement("div");
    statusWrap.className = "status-cell";

    const topRow = document.createElement("div");
    topRow.className = "status-top-row";

    const btnDelete = document.createElement("button");
    btnDelete.type = "button";
    btnDelete.className = "btn btn-icon-delete";
    btnDelete.title = `Delete application #${app.id}`;
    btnDelete.setAttribute("aria-label", `Delete application #${app.id}`);
    btnDelete.textContent = "🗑️";
    btnDelete.addEventListener("click", () => this.deleteApplication(app, btnDelete));

    if (isRejectedDoNotReach(app.status)) {
      row.classList.add("row-blocked");
      const tag = document.createElement("span");
      tag.className = "rejected-dnr-tag";
      tag.title = "Future CV generation for this company is blocked";
      tag.textContent = "🚫 Rejected/don't reach";
      topRow.appendChild(tag);
      topRow.appendChild(btnDelete);
      statusWrap.appendChild(topRow);
      container.appendChild(statusWrap);
      return;
    }

    row.classList.remove("row-blocked");
    const isSent = app.status?.toLowerCase() === "sent" || !!app.submissionDateTime;

    if (isSent) {
      const sentInfo = document.createElement("div");
      const dateStr = app.submissionDateTime ? app.submissionDateTime.substring(0, 16) : "Sent";
      sentInfo.innerHTML = `
        <span class="sent-tag">✓ Sent</span>
        <div class="sent-sub">${this.escapeHtml(dateStr)}</div>
      `;
      topRow.appendChild(sentInfo);
    } else {
      const btnSent = document.createElement("button");
      btnSent.type = "button";
      btnSent.className = "btn btn-sm btn-sent";
      btnSent.textContent = "Mark as Sent";
      btnSent.addEventListener("click", () => this.markAsSent(app, btnSent, container, row));
      topRow.appendChild(btnSent);
    }

    topRow.appendChild(btnDelete);
    statusWrap.appendChild(topRow);

    const btnRejectDnr = document.createElement("button");
    btnRejectDnr.type = "button";
    btnRejectDnr.className = "btn btn-sm btn-reject-dnr";
    btnRejectDnr.title = `Mark ${app.company} as '${STATUS_REJECTED_DO_NOT_REACH}' to block future CV generation`;
    btnRejectDnr.textContent = "🚫 Rejected/don't reach";
    btnRejectDnr.addEventListener("click", () => this.markAsRejectedDoNotReach(app, btnRejectDnr, container, row));
    statusWrap.appendChild(btnRejectDnr);

    container.appendChild(statusWrap);
  }

  private async markAsSent(
    app: JobApplication,
    button: HTMLButtonElement,
    container: HTMLElement,
    row: HTMLTableRowElement
  ): Promise<void> {
    button.disabled = true;
    button.textContent = "Saving...";

    try {
      const nowStr = new Date().toISOString().replace("T", " ").substring(0, 19);
      const res = await fetch(
        `${API_BASE}/api/applications/${app.id}/status?status=Sent&submissionDate=${encodeURIComponent(nowStr)}`,
        { method: "PATCH" }
      );

      if (!res.ok) {
        const errData = await this.parseApiResponse(res);
        throw new Error(errData.error || `HTTP ${res.status}`);
      }

      app.status = "Sent";
      app.submissionDateTime = nowStr;
      this.renderStatusCell(app, container, row);
      this.showToast("Marked application as Sent!", "success");
    } catch (err: any) {
      button.disabled = false;
      button.textContent = "Mark as Sent";
      const message = err?.message || "Unknown error";
      this.showToast(`Failed to update status: ${message}`, "error");
      this.showErrorBanner({
        errorCode: "STATUS_UPDATE_FAILED",
        error: `Failed to update status for application #${app.id}: ${message}`,
        timestamp: new Date().toISOString(),
      });
    }
  }

  private async markAsRejectedDoNotReach(
    app: JobApplication,
    button: HTMLButtonElement,
    container: HTMLElement,
    row: HTMLTableRowElement
  ): Promise<void> {
    button.disabled = true;
    button.textContent = "Saving...";

    try {
      const res = await fetch(
        `${API_BASE}/api/applications/${app.id}/status?status=${encodeURIComponent(STATUS_REJECTED_DO_NOT_REACH)}`,
        { method: "PATCH" }
      );

      if (!res.ok) {
        const errData = await this.parseApiResponse(res);
        throw new Error(errData.error || `HTTP ${res.status}`);
      }

      app.status = STATUS_REJECTED_DO_NOT_REACH;
      this.renderStatusCell(app, container, row);
      this.showToast(`Marked ${app.company} as "${STATUS_REJECTED_DO_NOT_REACH}". Future CVs for this company will be blocked.`, "info");
    } catch (err: any) {
      button.disabled = false;
      button.textContent = "🚫 Rejected/don't reach";
      const message = err?.message || "Unknown error";
      this.showToast(`Failed to update status: ${message}`, "error");
      this.showErrorBanner({
        errorCode: "STATUS_UPDATE_FAILED",
        error: `Failed to mark application #${app.id} as "${STATUS_REJECTED_DO_NOT_REACH}": ${message}`,
        timestamp: new Date().toISOString(),
      });
    }
  }

  private async deleteApplication(app: JobApplication, button: HTMLButtonElement): Promise<void> {
    const confirmed = window.confirm(
      `Delete application #${app.id} (${app.company} — ${app.position}) from the database?`
    );
    if (!confirmed) return;

    button.disabled = true;

    try {
      const res = await fetch(`${API_BASE}/api/applications/${app.id}`, {
        method: "DELETE",
      });

      if (!res.ok) {
        const errData = await this.parseApiResponse(res);
        throw new Error(errData.error || `HTTP ${res.status}`);
      }

      this.applications = this.applications.filter((a) => a.id !== app.id);
      this.renderTable();
      this.showToast(`Deleted application #${app.id} (${app.company}).`, "success");
    } catch (err: any) {
      button.disabled = false;
      const message = err?.message || "Unknown error";
      this.showToast(`Failed to delete application: ${message}`, "error");
      this.showErrorBanner({
        errorCode: "DELETE_FAILED",
        error: `Failed to delete application #${app.id}: ${message}`,
        timestamp: new Date().toISOString(),
      });
    }
  }

  private togglePastePanel(): void {
    const isHidden = this.pastePanel.classList.toggle("hidden");
    if (!isHidden) {
      this.pasteJdInput.focus();
    }
  }

  private async pasteFromClipboard(): Promise<void> {
    try {
      const clipText = await navigator.clipboard.readText();
      if (!clipText || !clipText.trim()) {
        this.showToast("Clipboard is empty.", "info");
        return;
      }
      this.pasteJdInput.value = clipText.trim();
      this.pasteJdInput.focus();
      this.showToast("Pasted text from clipboard.", "info");
    } catch (err: any) {
      this.showToast(`Clipboard read blocked — press Ctrl+V in the box instead. (${err?.message || ""})`, "info");
      this.pasteJdInput.focus();
    }
  }

  private async submitPastedJd(): Promise<void> {
    const text = this.pasteJdInput.value.trim();
    if (text.length < 30) {
      this.showToast("Please paste a full job description (at least 30 characters).", "error");
      this.pasteJdInput.focus();
      return;
    }

    const closedMatch = detectClosedJobText(text);
    if (closedMatch) {
      await this.reportClosedJobBlocker(closedMatch);
      return;
    }

    const sourceUrl = this.pasteSourceInput.value.trim() || undefined;
    this.submitPasteBtn.disabled = true;
    this.captureBtn.disabled = true;
    const stopTicker = this.startProgressTicker(this.submitPasteBtn, "Processing");

    try {
      const ok = await this.submitJobDescription(text, sourceUrl);
      if (ok) {
        this.pasteJdInput.value = "";
        this.pasteSourceInput.value = "";
        this.pastePanel.classList.add("hidden");
      }
    } finally {
      stopTicker();
      this.submitPasteBtn.disabled = false;
      this.captureBtn.disabled = false;
      this.submitPasteBtn.textContent = "🚀 Send to Agent";
    }
  }

  private async submitJobDescription(content: string, sourceUrl?: string): Promise<boolean> {
    await this.clearErrorBanner();
    this.showToast("Processing JD with Agent (extracting, validating & tailoring)...", "info", true);

    try {
      const res = await this.fetchWithTimeout(
        `${API_BASE}/api/job-description`,
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            content,
            sourceUrl,
          }),
        },
        AGENT_REQUEST_TIMEOUT_MS
      );

      const data = await this.parseApiResponse(res);

      if (res.ok && data.success) {
        await this.clearErrorBanner();
        const timeTag = typeof data.processingTimeMs === "number" && data.processingTimeMs > 0
          ? ` in ${(data.processingTimeMs / 1000).toFixed(1)}s`
          : "";
        this.showToast(`Success${timeTag}! Tailored documents created for ${data.company} - ${data.position}`, "success");
        await this.loadApplications();
        return true;
      }

      const storedErr: StoredCaptureError = {
        httpStatus: res.status,
        errorCode: data.errorCode || (data.isClosed ? "JOB_CLOSED" : data.isDuplicate ? "DUPLICATE_APPLICATION" : `HTTP_${res.status}`),
        error: data.error || (data.isDuplicate ? "Duplicate application detected!" : "Agent processing failed."),
        company: data.company,
        position: data.position,
        location: data.location,
        isDuplicate: data.isDuplicate,
        isClosed: data.isClosed,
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
      return false;
    } catch (err: any) {
      const message = err?.message || String(err);
      const storedErr: StoredCaptureError = {
        errorCode: message.toLowerCase().includes("fetch") ? "CONNECTION_FAILED" : "CAPTURE_ERROR",
        error: message,
        timestamp: new Date().toISOString(),
      };
      this.showErrorBanner(storedErr);
      this.showToast(message, "error");
      return false;
    }
  }

  private async reportClosedJobBlocker(
    closedReason?: string | null,
    meta?: { company?: string; position?: string; location?: string }
  ): Promise<void> {
    const message = buildClosedJobErrorMessage(closedReason);
    const storedErr: StoredCaptureError = {
      errorCode: "JOB_CLOSED",
      error: message,
      company: meta?.company,
      position: meta?.position,
      location: meta?.location,
      isClosed: true,
      timestamp: new Date().toISOString(),
    };
    try {
      await chrome.storage.local.set({ [LAST_ERROR_STORAGE_KEY]: storedErr });
    } catch {
      // ignore
    }
    this.showErrorBanner(storedErr);
    this.showToast(message, "error");
  }

  private async captureActiveTab(): Promise<void> {
    this.captureBtn.disabled = true;
    this.submitPasteBtn.disabled = true;
    this.captureBtn.textContent = "⏳ Extracting page...";
    let stopTicker: (() => void) | null = null;

    try {
      const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
      if (!tab?.id) {
        throw new Error("No active browser tab found.");
      }

      let response: ExtractedPageJd;
      try {
        response = await this.sendMessageWithTimeout<ExtractedPageJd>(tab.id, { action: "EXTRACT_JD" });
      } catch {
        await chrome.scripting.executeScript({
          target: { tabId: tab.id },
          files: ["content.js"],
        });
        response = await this.sendMessageWithTimeout<ExtractedPageJd>(tab.id, { action: "EXTRACT_JD" });
      }

      if (response?.error) {
        throw new Error(`Page extraction failed: ${response.error}`);
      }

      if (response?.isClosed) {
        await this.reportClosedJobBlocker(response.closedReason, {
          company: response.companyHint,
          position: response.positionHint,
          location: response.locationHint,
        });
        return;
      }

      if (!response || !response.text || response.text.trim().length < 50) {
        throw new Error(
          "Could not extract job description from active tab. Highlight text, open a job post, or use 'Paste Text'."
        );
      }

      stopTicker = this.startProgressTicker(this.captureBtn, "Processing");
      await this.submitJobDescription(response.text, response.url);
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
      if (stopTicker) stopTicker();
      this.captureBtn.disabled = false;
      this.submitPasteBtn.disabled = false;
      this.captureBtn.textContent = "📥 Capture Tab";
    }
  }

  private renderError(message: string): void {
    this.tableBody.innerHTML = `
      <tr>
        <td colspan="7" class="placeholder-row" style="color: #f87171;">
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
