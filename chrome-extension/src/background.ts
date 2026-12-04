// Background Service Worker for Job Hunting Agent Extension
import { buildClosedJobErrorMessage } from "./closedJob";
import { ExtractedPageJd, PostJobResponse, StoredCaptureError } from "./types";

const API_BASE = "http://localhost:5005";
const MENU_CAPTURE_ID = "capture-job-description";
const LAST_ERROR_STORAGE_KEY = "lastCaptureError";

// 1x1 transparent PNG data URI so Chrome notifications always render reliably
const NOTIFICATION_ICON =
  "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.create({
    id: MENU_CAPTURE_ID,
    title: "Capture Job Description & Send to Agent",
    contexts: ["page", "selection"],
  });
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId === MENU_CAPTURE_ID && tab?.id) {
    await handleCaptureFromTab(tab.id);
  }
});

async function parseApiJson(res: Response): Promise<PostJobResponse> {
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

function buildErrorNotification(data: PostJobResponse, httpStatus: number): { title: string; message: string } {
  const violations = data.restrictionViolations ?? [];
  const missingReqs = data.missingRequirements ?? [];
  const missingFields = data.missingFields ?? [];

  if (data.errorCode === "COMPANY_REJECTED_DO_NOT_REACH") {
    return {
      title: "Blocked — Rejected/don't reach",
      message: data.error || `Company '${data.company || ""}' is marked as 'Rejected/don't reach'.`,
    };
  }

  if (violations.length > 0 && missingReqs.length > 0) {
    const vText = violations.map((v) => `${v.rule || v.category}: ${v.detail}`).join("; ");
    const mText = missingReqs.map((m) => m.item).join(", ");
    return {
      title: "Rejected — Restrictions & Missing Skills",
      message: `${vText} | Missing required: ${mText}`,
    };
  }

  if (violations.length > 0) {
    const summary = violations.map((v) => `${v.rule || v.category}: ${v.detail}`).join(" | ");
    return {
      title: "Restriction Violation",
      message: summary,
    };
  }

  if (missingReqs.length > 0) {
    const summary = missingReqs.map((m) => `${m.item} (${m.type || "skill"})`).join(", ");
    return {
      title: "Missing Required Skills",
      message: `Missing required from profile: ${summary}`,
    };
  }

  if (data.isClosed || data.errorCode === "JOB_CLOSED") {
    return {
      title: "Job Closed — Not Accepting Applications",
      message: data.error || "This job posting is no longer accepting applications.",
    };
  }

  if (data.isDuplicate) {
    return {
      title: "Duplicate Application",
      message: data.error || `Duplicate application detected for ${data.company || ""} ${data.position || ""}`.trim(),
    };
  }

  if (missingFields.length > 0) {
    return {
      title: "Missing JD Fields",
      message: data.error || `Missing fields: ${missingFields.join(", ")}`,
    };
  }

  return {
    title: `Agent Error (HTTP ${httpStatus})`,
    message: data.error || "Agent processing failed.",
  };
}

const TAB_EXTRACT_TIMEOUT_MS = 5000;
const AGENT_REQUEST_TIMEOUT_MS = 90000;

function sendMessageWithTimeout<T>(tabId: number, message: unknown, timeoutMs = TAB_EXTRACT_TIMEOUT_MS): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    const timer = setTimeout(() => {
      reject(new Error(`Page extraction timed out after ${Math.round(timeoutMs / 1000)}s.`));
    }, timeoutMs);

    chrome.tabs
      .sendMessage(tabId, message)
      .then((res) => {
        clearTimeout(timer);
        resolve(res as T);
      })
      .catch((err) => {
        clearTimeout(timer);
        reject(err);
      });
  });
}

async function handleCaptureFromTab(tabId: number) {
  try {
    let response: ExtractedPageJd | undefined;
    try {
      response = await sendMessageWithTimeout<ExtractedPageJd>(tabId, { action: "EXTRACT_JD" });
    } catch {
      await chrome.scripting.executeScript({
        target: { tabId },
        files: ["content.js"],
      });
      response = await sendMessageWithTimeout<ExtractedPageJd>(tabId, { action: "EXTRACT_JD" });
    }

    if (response?.error) {
      throw new Error(`Page extraction failed: ${response.error}`);
    }

    if (response?.isClosed) {
      const closedMessage = buildClosedJobErrorMessage(response.closedReason);
      const err: StoredCaptureError = {
        errorCode: "JOB_CLOSED",
        error: closedMessage,
        company: response.companyHint,
        position: response.positionHint,
        location: response.locationHint,
        isClosed: true,
        timestamp: new Date().toISOString(),
      };
      await chrome.storage.local.set({ [LAST_ERROR_STORAGE_KEY]: err });
      showNotification("Job Closed — Not Accepting Applications", closedMessage);
      return;
    }

    if (!response || !response.text) {
      const err: StoredCaptureError = {
        errorCode: "EXTRACT_FAILED",
        error: "Could not extract job description text from the current page.",
        timestamp: new Date().toISOString(),
      };
      await chrome.storage.local.set({ [LAST_ERROR_STORAGE_KEY]: err });
      showNotification("Extraction Error", err.error);
      return;
    }

    showNotification("Processing", "Sending job description to Agent at localhost:5005...");

    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), AGENT_REQUEST_TIMEOUT_MS);
    let apiResponse: Response;
    try {
      apiResponse = await fetch(`${API_BASE}/api/job-description`, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
        },
        signal: controller.signal,
        body: JSON.stringify({
          content: response.text,
          sourceUrl: response.url,
        }),
      });
    } finally {
      clearTimeout(timer);
    }

    const data = await parseApiJson(apiResponse);

    if (apiResponse.ok && data.success) {
      await chrome.storage.local.remove(LAST_ERROR_STORAGE_KEY);
      showNotification(
        "Application Created!",
        `Tailored CV & Cover Letter generated for ${data.company} - ${data.position}`
      );
    } else {
      const storedError: StoredCaptureError = {
        httpStatus: apiResponse.status,
        errorCode: data.errorCode || (data.isClosed ? "JOB_CLOSED" : data.isDuplicate ? "DUPLICATE_APPLICATION" : `HTTP_${apiResponse.status}`),
        error: data.error || "Agent processing failed.",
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
      await chrome.storage.local.set({ [LAST_ERROR_STORAGE_KEY]: storedError });

      const notif = buildErrorNotification(data, apiResponse.status);
      showNotification(notif.title, notif.message);
    }
  } catch (err: any) {
    const errMsg = `Ensure JobHuntingAgent is running on port 5005. (${err?.message || err})`;
    const storedError: StoredCaptureError = {
      errorCode: "CONNECTION_FAILED",
      error: errMsg,
      timestamp: new Date().toISOString(),
    };
    await chrome.storage.local.set({ [LAST_ERROR_STORAGE_KEY]: storedError });
    showNotification("Connection Failed", errMsg);
  }
}

function showNotification(title: string, message: string) {
  chrome.notifications.create({
    type: "basic",
    iconUrl: NOTIFICATION_ICON,
    title: `[JobHunting Agent] ${title}`,
    message: message.length > 350 ? `${message.slice(0, 347)}...` : message,
    priority: 2,
  });
}
