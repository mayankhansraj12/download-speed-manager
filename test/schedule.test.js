// The schedule: its arithmetic, and the manager carrying it out on a clock the tests set. Nothing here waits for real time.
// This file runs in its own process (node --test starts one per file), so it can choose a time zone with daylight saving.
process.env.TZ = "Europe/Berlin";

import { test } from "node:test";
import assert from "node:assert/strict";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DownloadManager } from "../src/engine/manager.js";
import { limitAt, minutesOf, normalizeSchedule, stamp, startDue, stopDue, stopFor, timeText, unstamp, wallClock } from "../src/engine/schedule.js";

const MB = 1024 * 1024;
// December 2026 on the wall clock, as wall milliseconds.
const at = (day, hour, minute = 0, second = 0) => Date.UTC(2026, 11, day, hour, minute, second);
// A local time in December 2026 as a Date (winter: no daylight-saving change that month).
const local = (day, hour, minute = 0, second = 0) => new Date(2026, 11, day, hour, minute, second);

async function withManager(schedule, start, run) {
  const dir = await mkdtemp(join(tmpdir(), "dsm-schedule-"));
  const clock = { now: start };
  const manager = new DownloadManager({ dataDir: join(dir, "data"), downloadDir: dir, settings: { schedule }, now: () => clock.now });
  const said = [];
  manager.on("schedule", (text) => said.push(text));
  try {
    await run(manager, clock, said, dir);
  } finally {
    await manager.shutdown();
    await rm(dir, { recursive: true, force: true });
  }
}

test("schedule arithmetic: starts, stops and limits", () => {
  assert.equal(minutesOf("01:00"), 60);
  assert.equal(minutesOf("1:05"), 65);
  assert.equal(minutesOf("23:59"), 1439);
  for (const bad of ["", "24:00", "7", "12:60", "noon", null, undefined, "1:5", 60, "1".repeat(100_000)]) assert.equal(minutesOf(bad), null, String(bad).slice(0, 20));
  assert.equal(timeText(65), "01:05");
  assert.equal(wallClock(new Date(2026, 11, 14, 1, 30, 15)), at(14, 1, 30, 15));
  assert.equal(stamp(at(14, 1, 30, 15)), "2026-12-14T01:30");
  assert.equal(unstamp("2026-12-14T01:30"), at(14, 1, 30));
  assert.equal(unstamp("nonsense"), null);
  assert.equal(unstamp(undefined), null);

  const night = normalizeSchedule({ start: "01:00", stop: "07:00" });
  assert.equal(startDue(night, at(14, 0, 59, 59)), at(13, 1));
  assert.equal(startDue(night, at(14, 1)), at(14, 1));
  assert.equal(stopFor(night, at(14, 1)), at(14, 7));
  assert.equal(stopDue(night, at(14, 6, 59)), at(13, 7));
  assert.equal(stopDue(night, at(14, 7)), at(14, 7));

  const pastMidnight = normalizeSchedule({ start: "23:00", stop: "06:00" });
  assert.equal(stopFor(pastMidnight, at(14, 23)), at(15, 6));
  assert.equal(stopDue(pastMidnight, at(15, 5)), at(14, 6));
  assert.equal(stopDue(pastMidnight, at(15, 6)), at(15, 6));

  const stopOnly = normalizeSchedule({ stop: "07:00" });
  assert.equal(startDue(stopOnly, at(14, 12)), null);
  assert.equal(stopDue(stopOnly, at(14, 12)), at(14, 7));
  assert.equal(startDue(normalizeSchedule(), at(14, 12)), null);
  assert.equal(stopDue(normalizeSchedule(), at(14, 12)), null);

  const { limits } = normalizeSchedule({
    limits: [
      { from: "09:00", to: "18:00", bytesPerSecond: MB },
      { from: "22:00", to: "02:00", bytesPerSecond: 0 },
    ],
  });
  assert.equal(limitAt(limits, at(14, 8, 59)), null);
  assert.equal(limitAt(limits, at(14, 9))?.bytesPerSecond, MB);
  assert.equal(limitAt(limits, at(14, 17, 59))?.bytesPerSecond, MB);
  assert.equal(limitAt(limits, at(14, 18)), null);
  assert.equal(limitAt(limits, at(14, 22))?.bytesPerSecond, 0);
  assert.equal(limitAt(limits, at(15, 1, 59))?.bytesPerSecond, 0);
  assert.equal(limitAt(limits, at(15, 2)), null);
  assert.equal(limitAt(normalizeSchedule({ limits: [{ from: "05:00", to: "05:00", bytesPerSecond: 7 }] }).limits, at(14, 12))?.bytesPerSecond, 7);
});

test("a schedule that can't be read is refused, and says why", () => {
  assert.deepEqual(normalizeSchedule(), { start: null, stop: null, limits: [], lateStartMinutes: 60 });
  assert.deepEqual(normalizeSchedule({ start: "1:00", stop: "", limits: [{ from: "9:00", to: "18:00", bytesPerSecond: "1000.4" }], lateStartMinutes: 5 }), {
    start: "01:00",
    stop: null,
    limits: [{ from: "09:00", to: "18:00", bytesPerSecond: 1000 }],
    lateStartMinutes: 5,
  });
  const refused = (input, message) => assert.throws(() => normalizeSchedule(input), (err) => err.status === 400 && message.test(err.message), JSON.stringify(input));
  refused({ start: "25:00" }, /schedule\.start must be a time/);
  refused({ stop: "soon" }, /schedule\.stop must be a time/);
  refused({ start: "01:00", stop: "1:00" }, /can't be the same time/);
  refused({ limits: "none" }, /must be a list/);
  refused({ limits: [{ from: "09:00" }] }, /needs "from" and "to"/);
  refused({ limits: Array.from({ length: 9 }, () => ({ from: "09:00", to: "10:00" })) }, /8 limits at most/);
  refused([], /must be an object/);
  refused("01:00", /must be an object/);
});

test("the schedule is saved with the settings, and a bad one changes nothing", async () => {
  await withManager({ start: "1:00" }, local(14, 12), async (manager, clock, _said, dir) => {
    assert.deepEqual(manager.settings.schedule, { start: "01:00", stop: null, limits: [], lateStartMinutes: 60 });
    manager.updateSettings({ maxConcurrent: 2 });
    // A bad schedule from the API changes nothing, not even the other fields of the same request.
    assert.throws(() => manager.updateSettings({ maxConcurrent: 9, schedule: { start: "25:00" } }), (err) => err.status === 400);
    assert.equal(manager.settings.maxConcurrent, 2);
    assert.equal(manager.settings.schedule.start, "01:00");

    // Saved with the list, and read back with what was dealt with.
    const limits = [{ from: "09:00", to: "18:00", bytesPerSecond: 256 * 1024 }];
    manager.updateSettings({ schedule: { start: "01:00", stop: "07:00", limits } });
    manager.settings.schedule.lastStart = "2026-12-14T01:00"; // as the engine notes a start
    await manager.flush();
    const saved = JSON.parse(await readFile(join(dir, "data", "downloads.json"), "utf8")).settings.schedule;
    assert.deepEqual(saved, { start: "01:00", stop: "07:00", limits, lateStartMinutes: 60, lastStart: "2026-12-14T01:00" });
    const again = new DownloadManager({ dataDir: join(dir, "data"), downloadDir: dir, now: () => clock.now });
    await again.load();
    assert.deepEqual(again.settings.schedule, saved);
    // What was dealt with can't be set through the API.
    again.updateSettings({ schedule: { start: "01:00", lastStart: "2000-01-01T00:00" } });
    assert.equal(again.settings.schedule.lastStart, "2026-12-14T01:00");

    // A schedule edited by hand into something unreadable: a warning, and everything else in the file still loads.
    await writeFile(join(dir, "data", "downloads.json"), JSON.stringify({ version: 1, settings: { maxConcurrent: 5, schedule: { start: "99:99" } }, downloads: [] }));
    const third = new DownloadManager({ dataDir: join(dir, "data"), downloadDir: dir });
    const warnings = [];
    third.on("warning", (err) => warnings.push(err.message));
    await third.load();
    assert.equal(warnings.length, 1);
    assert.equal(third.settings.maxConcurrent, 5);
    assert.deepEqual(third.settings.schedule, { start: null, stop: null, limits: [], lateStartMinutes: 60 });
  });
});
