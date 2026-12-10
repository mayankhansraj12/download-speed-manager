import { test } from "node:test";
import assert from "node:assert/strict";
import { formatBytes } from "../public/format.js";
import { formatBytes as cliFormatBytes } from "../src/cli.js";

await import("../extension/shared.js"); // a classic script: it puts DSM on globalThis
const { DSM } = globalThis;

const MiB = 1024 * 1024;
const TiB = 1024 * 1024 * MiB;
const SIZES = [
  [0, "0 B"],
  [1023, "1023 B"],
  [1024, "1.00 KB"],
  [1536, "1.50 KB"],
  [10239, "10.0 KB"],
  [Math.floor(6 * MiB), "6.00 MB"],
  [Math.floor(6.03 * MiB), "6.03 MB"],
  [Math.floor(6.1 * MiB), "6.10 MB"],
  [Math.floor(99.94 * MiB), "99.9 MB"],
  [Math.floor(99.96 * MiB), "100 MB"],
  [Math.floor(1023.4 * MiB), "1023 MB"],
  [Math.floor(1023.6 * MiB), "1.00 GB"],
  [5000 * TiB, "5000 TB"],
];

test("sizes keep a steady width in the page, the CLI and the extension", () => {
  for (const [name, format] of [["page", formatBytes], ["CLI", cliFormatBytes]]) {
    assert.equal(format(null), "?", name);
    for (const [bytes, text] of SIZES) assert.equal(format(bytes), text, `${name}: ${bytes}`);
    const widths = new Set();
    for (let b = Math.floor(5.9 * MiB); b <= 6.2 * MiB; b += 1024) widths.add(format(b).length);
    assert.equal(widths.size, 1, `${name}: widths ${[...widths]}`);
  }
  for (const [bytes, text] of SIZES.filter(([bytes]) => bytes > 0)) assert.equal(DSM.formatBytes(bytes), text, `extension: ${bytes}`);
  assert.equal(DSM.formatBytes(0), "", "the extension shows nothing for an unknown size");
});

test("the extension names its browser without guessing", () => {
  const chromium = (...brands) => ({ userAgentData: { brands: brands.map((brand) => ({ brand, version: "131" })) }, userAgent: "Mozilla/5.0 Chrome/131" });
  assert.equal(DSM.browserName(chromium("Not A(Brand", "Brave", "Chromium")), "Brave");
  assert.equal(DSM.browserName(chromium("Microsoft Edge", "Chromium", "Not A(Brand")), "Edge");
  assert.equal(DSM.browserName(chromium("Google Chrome", "Chromium", "Not A(Brand")), "Chrome");
  assert.equal(DSM.browserName(chromium("Chromium", "Not A(Brand")), "Other");
  assert.equal(DSM.browserName({ userAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:133.0) Gecko/20100101 Firefox/133.0" }), "Firefox");
  assert.equal(DSM.browserName({ userAgent: "Mozilla/5.0 Safari/605.1.15" }), "Other");
});
