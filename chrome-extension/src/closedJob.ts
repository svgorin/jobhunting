const CLOSED_JOB_PATTERNS: RegExp[] = [
  /\bno\s+longer\s+accepting\s+(?:applications|applicants|resumes|candidates)\b/i,
  /\bnot\s+(?:currently\s+)?accepting\s+(?:new\s+)?(?:applications|applicants|resumes|candidates)\b/i,
  /\b(?:this\s+)?(?:job\s+posting|job|position|role|posting|opening|vacancy|requisition)\s+(?:is\s+no\s+longer\s+available|has\s+expired|is\s+(?:now\s+)?closed|has\s+been\s+closed|has\s+been\s+filled|is\s+filled)\b/i,
  /\bapplications?\s+(?:are|have)\s+(?:now\s+)?closed\b/i,
  /\bapplication\s+(?:window|period)\s+(?:is|has)\s+closed\b/i,
  /\bapplication\s+deadline\s+has\s+passed\b/i,
];

const ACTIVE_JOB_CONTAINER_SELECTORS = [
  ".jobs-details-top-card__apply-error",
  ".job-details-jobs-unified-top-card",
  ".jobs-unified-top-card",
  ".top-card-layout",
  ".jobs-details__main-content",
  ".jobsearch-JobComponent",
  ".posting-page",
  "[data-automation-id='jobPostingHeader']",
];

const EXCLUDED_SIDEBAR_SELECTORS = [
  ".scaffold-layout__list",
  ".jobs-search-results-list",
  ".jobs-similar-jobs",
  ".similar-jobs",
  "aside",
  "nav",
  "footer",
  "script",
  "style",
  "noscript",
];

export function detectClosedJobText(text: string | null | undefined): string | null {
  if (!text) return null;
  for (const pattern of CLOSED_JOB_PATTERNS) {
    const match = text.match(pattern);
    if (match?.[0]) {
      return match[0].replace(/\s+/g, " ").trim();
    }
  }
  return null;
}

export function buildClosedJobErrorMessage(matchedPhrase?: string | null): string {
  const phrase = matchedPhrase?.trim();
  return phrase
    ? `Job posting is closed and cannot be applied to (detected: "${phrase}").`
    : "Job posting is closed and no longer accepting applications.";
}

function getScopedTextExcludingSidebars(el: Element): string {
  const clone = el.cloneNode(true) as Element;
  for (const excluded of EXCLUDED_SIDEBAR_SELECTORS) {
    clone.querySelectorAll(excluded).forEach((node) => node.remove());
  }
  return clone.textContent || "";
}

function isInsideExcludedSidebar(el: Element): boolean {
  return EXCLUDED_SIDEBAR_SELECTORS.some((selector) => el.closest(selector) !== null);
}

/**
 * Inspects the active job posting region in the DOM for closed/expired banners
 * (e.g., LinkedIn's "No longer accepting applications" alert) without falsely
 * triggering on other jobs in a split-pane search results list.
 */
export function detectClosedJobInDocument(doc: Document): string | null {
  let foundDedicatedContainer = false;

  for (const selector of ACTIVE_JOB_CONTAINER_SELECTORS) {
    const container = doc.querySelector(selector);
    if (!container) continue;
    foundDedicatedContainer = true;
    const match = detectClosedJobText(getScopedTextExcludingSidebars(container));
    if (match) {
      return match;
    }
  }

  // Fallback for newer obfuscated/SDUI layouts (e.g., LinkedIn React job detail panes) or generic job sites
  if (!foundDedicatedContainer) {
    const mainRoots = doc.querySelectorAll("main, [role='main'], article");
    for (const root of Array.from(mainRoots)) {
      const match = detectClosedJobText(getScopedTextExcludingSidebars(root));
      if (match) {
        return match;
      }
    }
  }

  // Check explicit alert/feedback banners outside job-list sidebars
  const alertElements = doc.querySelectorAll(
    ".artdeco-inline-feedback, .artdeco-inline-feedback__message, [role='alert'], [role='status']"
  );
  for (const alertEl of Array.from(alertElements)) {
    if (isInsideExcludedSidebar(alertEl)) continue;
    const match = detectClosedJobText(alertEl.textContent);
    if (match) {
      return match;
    }
  }

  return null;
}
