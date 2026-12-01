// Content script to extract job description text from current active tab

function extractPageContent(): { text: string; url: string; title: string } {
  // If user selected text, use selection first
  const selection = window.getSelection()?.toString().trim();
  if (selection && selection.length > 50) {
    return {
      text: selection,
      url: window.location.href,
      title: document.title,
    };
  }

  // Common job description selectors on LinkedIn, Indeed, Glassdoor, etc.
  const commonSelectors = [
    ".jobs-description-content__text",
    ".jobs-description__container",
    ".jobs-box__html-content",
    "#job-details",
    ".jobsearch-jobDescriptionText",
    "[data-automation='jobDescription']",
    ".job-description",
    "article",
    "main",
  ];

  for (const selector of commonSelectors) {
    const el = document.querySelector(selector);
    if (el && el.textContent && el.textContent.trim().length > 100) {
      return {
        text: (el as HTMLElement).innerText.trim(),
        url: window.location.href,
        title: document.title,
      };
    }
  }

  // Fallback to full document body innerText
  return {
    text: document.body.innerText.trim(),
    url: window.location.href,
    title: document.title,
  };
}

// Listen for messages from background script or popup
chrome.runtime.onMessage.addListener((request, sender, sendResponse) => {
  if (request.action === "EXTRACT_JD") {
    const data = extractPageContent();
    sendResponse(data);
  }
  return true;
});
