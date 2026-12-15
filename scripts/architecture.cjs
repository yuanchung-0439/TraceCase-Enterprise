/** Render all diagrams in Chromium and export an offline technical manual. */
const { chromium } = require("playwright");
const { execFileSync } = require("node:child_process");
const fs = require("node:fs");
const path = require("node:path");
const modules =
  process.argv[2] || "dist/tools/node_modules/mermaid/dist/mermaid.min.js";
const docs = [
  "docs/architecture.md",
  "docs/security.md",
  "docs/production.md",
  "docs/performance/security-release.md",
  "docs/api.md",
  "docs/workflow-studio.md",
  "docs/drive.md",
  "docs/protected-desktop.md",
  "README.md",
];
(async () => {
  const browser = await chromium.launch({
    channel: process.env.BROWSER_CHANNEL || undefined,
  });
  try {
    const page = await browser.newPage({
      viewport: { width: 1600, height: 1000 },
    });
    await page.route(/^https?:/, (r) => r.abort());
    await page.addScriptTag({ path: modules });
    await page.evaluate(() =>
      mermaid.initialize({
        startOnLoad: false,
        securityLevel: "strict",
        theme: "base",
        themeVariables: {
          primaryColor: "#e4f3f3",
          primaryBorderColor: "#39877f",
          secondaryColor: "#edf3ff",
          tertiaryColor: "#f8fafb",
          lineColor: "#416782",
          fontFamily: "system-ui",
          fontSize: "15px",
        },
      }),
    );
    const charts = [];
    for (const file of docs) {
      const source = fs.readFileSync(file, "utf8");
      const diagrams = source.matchAll(/\x60{3}mermaid\n([\s\S]*?)\x60{3}/g);
      for (const [_, code] of diagrams) {
        const index = charts.length;
        try {
          charts.push(
            await page.evaluate(
              async ({ code, index }) => {
                const { svg } = await mermaid.render("tcdiagram" + index, code);
                if (!svg.includes("viewBox")) throw Error("missing viewBox");
                return svg;
              },
              { code, index },
            ),
          );
        } catch (e) {
          throw Error(file + " diagram " + index + " " + e.message);
        }
      }
    }
    console.log(charts.length, "Mermaid diagrams rendered");
    fs.mkdirSync("dist", { recursive: true });
    execFileSync(
      process.env.PYTHON || "python3",
      ["scripts/manual.py", ...docs.slice(0, -1)],
      { input: JSON.stringify(charts), stdio: ["pipe", "inherit", "inherit"] },
    );
    const file = path.resolve("dist/TraceCase-Architecture.html");
    await page.goto(require("node:url").pathToFileURL(file).href);
    const count = await page.locator("figure > svg").count();
    if (count < 22) throw Error("Incomplete manual");
    for (const width of [1360, 390]) {
      await page.setViewportSize({ width, height: 950 });
      if (
        await page.evaluate(
          () => document.documentElement.scrollWidth > innerWidth + 2,
        )
      )
        throw Error("Overflow " + width);
      if (process.env.SHOTS)
        await page.screenshot({ path: "dist/architecture-" + width + ".png" });
    }
    console.log("Offline manual", count, "diagrams", file);
  } finally {
    await browser.close();
  }
})();
