import { cpSync, existsSync, mkdirSync } from "fs";
import { join } from "path";

const isWatch = process.argv.includes("--watch");
const outDir = join(import.meta.dir, "dist");

if (!existsSync(outDir)) {
  mkdirSync(outDir, { recursive: true });
}

async function build() {
  console.log("[Build] Bundling TypeScript files with Bun...");

  const result = await Bun.build({
    entrypoints: [
      join(import.meta.dir, "src/background.ts"),
      join(import.meta.dir, "src/content.ts"),
      join(import.meta.dir, "src/popup.ts"),
    ],
    outdir: outDir,
    target: "browser",
    format: "esm",
    minify: false,
    sourcemap: "inline",
  });

  if (!result.success) {
    console.error("[Build Error]", result.logs);
    process.exit(1);
  }

  // Copy static assets
  const staticFiles = [
    { src: "src/manifest.json", dest: "manifest.json" },
    { src: "src/popup.html", dest: "popup.html" },
    { src: "src/popup.css", dest: "popup.css" },
  ];

  for (const file of staticFiles) {
    const srcPath = join(import.meta.dir, file.src);
    const destPath = join(outDir, file.dest);
    if (existsSync(srcPath)) {
      cpSync(srcPath, destPath);
    }
  }

  console.log("✓ [Build] Extension built successfully into dist/");
}

await build();

if (isWatch) {
  console.log("[Build] Watching for changes...");
}
