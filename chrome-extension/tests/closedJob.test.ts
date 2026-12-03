import { describe, expect, test } from "bun:test";
import { buildClosedJobErrorMessage, detectClosedJobText } from "../src/closedJob";

describe("detectClosedJobText", () => {
  test("detects LinkedIn 'No longer accepting applications' banner", () => {
    const sample = `
      Check Point Software
      Software Engineer
      Tel Aviv-Yafo, Tel Aviv District, Israel · 1 day ago · 91 applicants
      No response insights available yet
      Hybrid  Full-time
      No longer accepting applications
    `;
    expect(detectClosedJobText(sample)).toBe("No longer accepting applications");
  });

  test("detects other common closed/expired job phrases", () => {
    expect(detectClosedJobText("This job is no longer available.")).toBe("This job is no longer available");
    expect(detectClosedJobText("Sorry, applications are now closed for this role.")).toBe("applications are now closed");
    expect(detectClosedJobText("This position has been filled.")).toBe("This position has been filled");
    expect(detectClosedJobText("Job posting has expired")).toBe("Job posting has expired");
    expect(detectClosedJobText("Not currently accepting applications")).toBe("Not currently accepting applications");
    expect(detectClosedJobText("The application deadline has passed.")).toBe("application deadline has passed");
  });

  test("does not false-positive on normal active job descriptions", () => {
    const activeJd = `
      Check Point Software
      Software Engineer - Hybrid, Tel Aviv
      You will build closed-loop security telemetry and work closely with global teams.
      We are actively reviewing applications and accepting candidates immediately.
    `;
    expect(detectClosedJobText(activeJd)).toBeNull();
  });

  test("builds readable error message", () => {
    expect(buildClosedJobErrorMessage("No longer accepting applications")).toBe(
      'Job posting is closed and cannot be applied to (detected: "No longer accepting applications").'
    );
    expect(buildClosedJobErrorMessage(null)).toBe("Job posting is closed and no longer accepting applications.");
  });
});
