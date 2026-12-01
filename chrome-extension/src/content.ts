// Content script to extract focused job posting content (Position Title, Company, Location, and Job Description body)
// while stripping webpage chrome, navigation, sidebars, similar jobs, and promotional noise.

interface ExtractedPageJd {
  text: string;
  url: string;
  title: string;
  positionHint?: string;
  companyHint?: string;
  locationHint?: string;
}

interface JsonLdJobPosting {
  title?: string;
  company?: string;
  location?: string;
  description?: string;
}

const NOISE_ELEMENT_SELECTORS = [
  "script",
  "style",
  "noscript",
  "svg",
  "iframe",
  "nav",
  "footer",
  "aside",
  "[role='navigation']",
  "[role='banner']",
  "[role='contentinfo']",
  "[role='complementary']",
  "[aria-hidden='true']",
  ".jobs-similar-jobs",
  ".similar-jobs",
  ".jobs-details__salary-main-rail-card",
  ".job-details-how-you-match-card",
  ".jobs-premium-applicant-insights",
  ".jobs-company__box",
  ".jobs-poster__wrapper",
  ".artdeco-toast-item",
  ".cookie-banner",
  "#onetrust-banner-sdk",
  "button",
];

function normalizeWhitespace(text: string): string {
  return text
    .replace(/\r\n/g, "\n")
    .replace(/[ \t]+\n/g, "\n")
    .replace(/\n{3,}/g, "\n\n")
    .trim();
}

function htmlToPlainText(html: string): string {
  const container = document.createElement("div");
  container.innerHTML = html;
  for (const sel of NOISE_ELEMENT_SELECTORS) {
    container.querySelectorAll(sel).forEach((n) => n.remove());
  }
  return normalizeWhitespace(container.innerText || container.textContent || "");
}

function extractCleanTextFromElement(el: Element): string {
  const clone = el.cloneNode(true) as HTMLElement;
  for (const sel of NOISE_ELEMENT_SELECTORS) {
    clone.querySelectorAll(sel).forEach((n) => n.remove());
  }
  // Attach temporarily off-screen if needed or use textContent/innerText
  // innerText on detached nodes falls back to textContent in Chromium; preserve line breaks for block tags
  clone.querySelectorAll("br").forEach((br) => br.replaceWith("\n"));
  clone.querySelectorAll("p, div, li, h1, h2, h3, h4, h5, h6, tr, section").forEach((block) => {
    block.prepend(document.createTextNode("\n"));
    block.append(document.createTextNode("\n"));
  });
  return normalizeWhitespace(clone.textContent || "");
}

function queryFirstText(selectors: string[]): string | undefined {
  for (const sel of selectors) {
    const el = document.querySelector(sel);
    if (el) {
      const text = normalizeWhitespace((el as HTMLElement).innerText || el.textContent || "");
      if (text && text.length <= 200) {
        return text;
      }
    }
  }
  return undefined;
}

function extractFromJsonLd(): JsonLdJobPosting | null {
  const scripts = document.querySelectorAll("script[type='application/ld+json']");
  for (const script of Array.from(scripts)) {
    const raw = script.textContent?.trim();
    if (!raw) continue;
    try {
      const parsed = JSON.parse(raw);
      const items = Array.isArray(parsed)
        ? parsed
        : Array.isArray(parsed?.["@graph"])
          ? parsed["@graph"]
          : [parsed];

      for (const item of items) {
        if (!item || typeof item !== "object") continue;
        const typeVal = item["@type"];
        const isJobPosting =
          typeVal === "JobPosting" || (Array.isArray(typeVal) && typeVal.includes("JobPosting"));
        if (!isJobPosting) continue;

        const title = typeof item.title === "string" ? item.title.trim() : undefined;
        let company: string | undefined;
        if (typeof item.hiringOrganization === "string") {
          company = item.hiringOrganization.trim();
        } else if (item.hiringOrganization && typeof item.hiringOrganization.name === "string") {
          company = item.hiringOrganization.name.trim();
        }

        let location: string | undefined;
        const locObj = Array.isArray(item.jobLocation) ? item.jobLocation[0] : item.jobLocation;
        if (locObj?.address) {
          const addr = locObj.address;
          const parts = [addr.addressLocality, addr.addressRegion, addr.addressCountry].filter(
            (p: unknown) => typeof p === "string" && p.trim().length > 0
          );
          if (parts.length > 0) location = parts.join(", ");
        }
        if (item.jobLocationType === "TELECOMMUTE") {
          location = location ? `${location} (Remote)` : "Remote";
        }

        const description =
          typeof item.description === "string" && item.description.trim().length > 40
            ? htmlToPlainText(item.description)
            : undefined;

        if (title || company || description) {
          return { title, company, location, description };
        }
      }
    } catch {
      // Ignore malformed JSON-LD blocks
    }
  }
  return null;
}

function extractMetadataHints(jsonLd: JsonLdJobPosting | null): {
  position?: string;
  company?: string;
  location?: string;
} {
  const position =
    queryFirstText([
      ".job-details-jobs-unified-top-card__job-title h1",
      ".job-details-jobs-unified-top-card__job-title",
      ".jobs-unified-top-card__job-title",
      ".top-card-layout__title",
      "[data-testid='jobsearch-JobInfoHeader-title']",
      ".posting-headline h2",
      "[data-qa='job-title']",
      "h1.job-title",
      "h1",
    ]) || jsonLd?.title;

  const company =
    queryFirstText([
      ".job-details-jobs-unified-top-card__company-name a",
      ".job-details-jobs-unified-top-card__company-name",
      ".jobs-unified-top-card__company-name a",
      ".jobs-unified-top-card__company-name",
      ".topcard__org-name-link",
      "[data-testid='inlineHeader-companyName']",
      "[data-company-name]",
      ".company-name",
    ]) || jsonLd?.company;

  const location =
    queryFirstText([
      ".job-details-jobs-unified-top-card__primary-description-container .tvm__text",
      ".job-details-jobs-unified-top-card__tertiary-description-container",
      ".jobs-unified-top-card__bullet",
      ".topcard__flavor--bullet",
      "[data-testid='inlineHeader-companyLocation']",
      ".posting-categories .location",
      "[data-qa='job-location']",
    ]) || jsonLd?.location;

  return { position, company, location };
}

function formatFocusedJd(
  body: string,
  meta: { position?: string; company?: string; location?: string }
): string {
  const headerLines: string[] = [];
  if (meta.position && !body.toLowerCase().includes(meta.position.toLowerCase())) {
    headerLines.push(`Position Title: ${meta.position}`);
  }
  if (meta.company && !body.toLowerCase().includes(meta.company.toLowerCase())) {
    headerLines.push(`Company: ${meta.company}`);
  }
  if (meta.location && !body.toLowerCase().includes(meta.location.toLowerCase())) {
    headerLines.push(`Location: ${meta.location}`);
  }

  return headerLines.length > 0
    ? `${headerLines.join("\n")}\n\nJob Description:\n${body}`
    : body;
}

function extractPageContent(): ExtractedPageJd {
  const jsonLd = extractFromJsonLd();
  const meta = extractMetadataHints(jsonLd);

  // 1. If user explicitly selected text, use selection + missing title/company headers
  const selection = window.getSelection()?.toString().trim();
  if (selection && selection.length > 40) {
    return {
      text: formatFocusedJd(normalizeWhitespace(selection), meta),
      url: window.location.href,
      title: document.title,
      positionHint: meta.position,
      companyHint: meta.company,
      locationHint: meta.location,
    };
  }

  // 2. Targeted job-description-only DOM containers (LinkedIn, Indeed, Greenhouse, Lever, Ashby, Workday, etc.)
  const jdBodySelectors = [
    ".jobs-description-content__text",
    ".jobs-description__content",
    ".jobs-description__container",
    ".jobs-box__html-content",
    "#job-details",
    ".show-more-less-html__markup",
    ".jobsearch-jobDescriptionText",
    "#jobDescriptionText",
    "[data-automation='jobDescription']",
    "[data-qa='job-description']",
    ".job-description",
    ".job__description",
    ".posting-page .content",
    "#content .body",
  ];

  for (const selector of jdBodySelectors) {
    const el = document.querySelector(selector);
    if (el) {
      const cleanedBody = extractCleanTextFromElement(el);
      if (cleanedBody.length > 100) {
        return {
          text: formatFocusedJd(cleanedBody, meta),
          url: window.location.href,
          title: document.title,
          positionHint: meta.position,
          companyHint: meta.company,
          locationHint: meta.location,
        };
      }
    }
  }

  // 3. Schema.org JSON-LD JobPosting description (very clean when available)
  if (jsonLd?.description && jsonLd.description.length > 100) {
    return {
      text: formatFocusedJd(jsonLd.description, meta),
      url: window.location.href,
      title: document.title,
      positionHint: meta.position,
      companyHint: meta.company,
      locationHint: meta.location,
    };
  }

  // 4. Generic semantic containers with noise elements stripped
  const fallbackSelectors = ["article", "main", "[role='main']"];
  for (const selector of fallbackSelectors) {
    const el = document.querySelector(selector);
    if (el) {
      const cleanedBody = extractCleanTextFromElement(el);
      if (cleanedBody.length > 100) {
        return {
          text: formatFocusedJd(cleanedBody, meta),
          url: window.location.href,
          title: document.title,
          positionHint: meta.position,
          companyHint: meta.company,
          locationHint: meta.location,
        };
      }
    }
  }

  // 5. Last-resort fallback: cleaned document.body (still strips nav/footer/aside/scripts/buttons)
  const cleanedBody = extractCleanTextFromElement(document.body);
  return {
    text: formatFocusedJd(cleanedBody, meta),
    url: window.location.href,
    title: document.title,
    positionHint: meta.position,
    companyHint: meta.company,
    locationHint: meta.location,
  };
}

// Listen for messages from background script or popup
chrome.runtime.onMessage.addListener((request, _sender, sendResponse) => {
  if (request.action === "EXTRACT_JD") {
    const data = extractPageContent();
    sendResponse(data);
  }
  return true;
});
