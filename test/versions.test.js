import { test } from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { USER_AGENT } from "../src/engine/http-client.js";
import { VERSION } from "../src/version.js";

const json = async (path) => JSON.parse(await readFile(new URL(`../${path}`, import.meta.url), "utf8"));

test("one version number everywhere", async () => {
  const { version } = await json("package.json");
  assert.match(version, /^\d+\.\d+\.\d+$/);
  assert.equal(VERSION, version);

  const lock = await json("package-lock.json");
  assert.equal(lock.version, version, "package-lock.json");
  assert.equal(lock.packages[""].version, version, "package-lock.json, root package");
  assert.equal((await json("extension/manifest.json")).version, version, "extension/manifest.json");
  await import("../extension/shared.js"); // a classic script: it puts DSM on globalThis
  assert.equal(globalThis.DSM.VERSION, version, "VERSION in extension/shared.js");

  // The newest released section of the CHANGELOG; [Unreleased] has no number and is skipped.
  const changelog = await readFile(new URL("../CHANGELOG.md", import.meta.url), "utf8");
  assert.equal(/^## \[(\d+\.\d+\.\d+)\]/m.exec(changelog)?.[1], version, "the newest CHANGELOG section");

  assert.ok(USER_AGENT.endsWith(`DownloadSpeedManager/${version}`), USER_AGENT);
});
