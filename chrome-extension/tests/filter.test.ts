import { describe, expect, test } from "bun:test";
import { createDebouncedHandler, filterApplicationsByCompany } from "../src/filter";
import { JobApplication } from "../src/types";

function makeApp(id: number, company: string, position = "Software Engineer"): JobApplication {
  return {
    id,
    jobHash: `hash-${id}`,
    company,
    position,
    dateGenerated: "2026-12-01",
    cvFileName: "cv.pdf",
    cvPath: "cv.pdf",
    coverLetterFileName: "cl.pdf",
    coverLetterPath: "cl.pdf",
    folderDirectory: "dir",
    status: "Generated",
    createdAt: "2026-12-01T10:00:00Z",
  };
}

describe("filterApplicationsByCompany", () => {
  const apps = [
    makeApp(1, "Acme Corp", "Senior Backend Engineer"),
    makeApp(2, "Houzz", "Payments Engineer"),
    makeApp(3, "Global Acme Labs", "Frontend Engineer"),
  ];

  test("returns all applications when query is empty or whitespace", () => {
    expect(filterApplicationsByCompany(apps, "")).toHaveLength(3);
    expect(filterApplicationsByCompany(apps, "   ")).toHaveLength(3);
  });

  test("filters case-insensitively on company column only", () => {
    const acmeMatches = filterApplicationsByCompany(apps, "  aCmE ");
    expect(acmeMatches.map((a) => a.id)).toEqual([1, 3]);

    // Position text should not match company filter
    const positionQuery = filterApplicationsByCompany(apps, "Payments");
    expect(positionQuery).toHaveLength(0);
  });
});

describe("createDebouncedHandler", () => {
  test("executes only once after user stops calling for the delay period", async () => {
    const calls: string[] = [];
    const debounced = createDebouncedHandler((value: string) => {
      calls.push(value);
    }, 60);

    debounced("h");
    await Bun.sleep(20);
    debounced("ho");
    await Bun.sleep(20);
    debounced("houzz");

    // Still within debounce window after the final call
    expect(calls).toEqual([]);

    await Bun.sleep(80);
    expect(calls).toEqual(["houzz"]);
  });

  test("cancel prevents pending execution", async () => {
    const calls: string[] = [];
    const debounced = createDebouncedHandler((value: string) => {
      calls.push(value);
    }, 50);

    debounced("acme");
    debounced.cancel();

    await Bun.sleep(70);
    expect(calls).toEqual([]);
  });

  test("flush executes pending call immediately and avoids duplicate run", async () => {
    const calls: string[] = [];
    const debounced = createDebouncedHandler((value: string) => {
      calls.push(value);
    }, 80);

    debounced("houzz");
    debounced.flush();
    expect(calls).toEqual(["houzz"]);

    await Bun.sleep(100);
    expect(calls).toEqual(["houzz"]);
  });
});
