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

test("the manager starts and stops by the clock, and runs a missed start only while it still makes sense", async () => {
  // A second before, at, and after the start.
  await withManager({ start: "01:00", stop: "07:00" }, local(14, 0, 59, 59), async (manager, clock, said) => {
    manager.settings.schedule.lastStart = "2026-12-13T01:00";
    manager.settings.schedule.lastStop = "2026-12-13T07:00";
    manager.tick();
    assert.deepEqual(said, []);
    clock.now = local(14, 1);
    manager.tick();
    manager.tick();
    assert.deepEqual(said, ["Scheduled start: there was nothing to download."]);
    assert.equal(manager.settings.schedule.lastStart, "2026-12-14T01:00");
    clock.now = local(14, 7);
    manager.tick();
    assert.equal(manager.settings.schedule.lastStop, "2026-12-14T07:00");
    assert.equal(said.length, 1); // nothing was running: nothing to say
  });
  // The server starts inside the window: the start runs late.
  await withManager({ start: "01:00", stop: "07:00" }, local(14, 3), async (manager, _clock, said) => {
    manager.settings.schedule.lastStart = "2026-12-13T01:00";
    const download = manager.add({ url: "http://127.0.0.1:9/never.bin", start: false });
    manager.tick();
    assert.deepEqual(said, ["Scheduled start: 1 download."]);
    assert.notEqual(download.status, "paused");
    await manager.pauseAll();
  });
  // After the window: missed.
  await withManager({ start: "01:00", stop: "07:00" }, local(14, 9), async (manager, _clock, said) => {
    manager.settings.schedule.lastStart = "2026-12-13T01:00";
    manager.tick();
    manager.tick();
    assert.equal(said.length, 1);
    assert.match(said[0], /^The scheduled start at 01:00 was missed/);
    assert.equal(manager.settings.schedule.lastStop, "2026-12-14T07:00");
  });
  // No stop time: an hour's grace.
  await withManager({ start: "01:00" }, local(14, 1, 59), async (manager, _clock, said) => {
    manager.settings.schedule.lastStart = "2026-12-13T01:00";
    manager.tick();
    assert.match(said[0], /^Scheduled start/);
  });
  await withManager({ start: "01:00" }, local(14, 2, 1), async (manager, _clock, said) => {
    manager.settings.schedule.lastStart = "2026-12-13T01:00";
    manager.tick();
    assert.match(said[0], /was missed/);
  });
  // A schedule set through the API counts from now; the clock put back ten minutes repeats nothing; days back forgets.
  await withManager({}, local(14, 1, 30), async (manager, clock, said) => {
    manager.tick();
    manager.updateSettings({ schedule: { start: "01:00" } });
    manager.tick();
    assert.deepEqual(said, []);
    assert.equal(manager.settings.schedule.lastStart, "2026-12-14T01:30");
    clock.now = local(15, 1);
    manager.tick();
    assert.equal(said.length, 1);
    clock.now = local(15, 0, 50);
    manager.tick();
    clock.now = local(15, 1);
    manager.tick();
    assert.equal(said.length, 1, "the same 01:00 again");
    clock.now = local(10, 12);
    manager.tick();
    assert.equal(manager.settings.schedule.lastStart, "2026-12-10T12:00");
    clock.now = local(11, 1);
    manager.tick();
    assert.equal(said.length, 2, "the next real 01:00");
  });
});

// Does this Node follow process.env.TZ? (It does from 16.2 on; a build without time zone data would not.)
const berlin = new Date(Date.UTC(2027, 5, 1, 12)).getHours() === 14;

test("a time the clock skips runs once, and a time it shows twice runs once", { skip: !berlin && "this Node ignores process.env.TZ" }, async () => {
  // 28 March 2027: 02:00 becomes 03:00. A start at 02:30 runs when the clock is past it.
  await withManager({ start: "02:30" }, new Date(Date.UTC(2027, 2, 28, 0, 59, 59)), async (manager, clock, said) => {
    manager.settings.schedule.lastStart = "2027-03-27T02:30";
    assert.equal(clock.now.getHours(), 1);
    manager.tick();
    assert.deepEqual(said, []);
    clock.now = new Date(clock.now.getTime() + 1000);
    assert.equal(`${clock.now.getHours()}:${clock.now.getMinutes()}`, "3:0");
    manager.tick();
    assert.equal(said.length, 1);
    clock.now = new Date(clock.now.getTime() + 3_600_000);
    manager.tick();
    assert.equal(said.length, 1);
  });
  // 31 October 2027: 03:00 becomes 02:00. A start at 02:30 runs the first time only.
  await withManager({ start: "02:30" }, new Date(Date.UTC(2027, 9, 31, 0, 29, 59)), async (manager, clock, said) => {
    manager.settings.schedule.lastStart = "2027-10-30T02:30";
    manager.tick();
    assert.deepEqual(said, []);
    clock.now = new Date(clock.now.getTime() + 1000);
    assert.equal(`${clock.now.getHours()}:${clock.now.getMinutes()}`, "2:30");
    manager.tick();
    assert.equal(said.length, 1);
    clock.now = new Date(clock.now.getTime() + 3_600_000);
    assert.equal(`${clock.now.getHours()}:${clock.now.getMinutes()}`, "2:30", "the second 02:30");
    manager.tick();
    assert.equal(said.length, 1);
    clock.now = new Date(clock.now.getTime() + 24 * 3_600_000);
    manager.tick();
    assert.equal(said.length, 2);
  });
});

test("the speed limit follows the time of day, and a limit set by hand holds until the schedule changes", async () => {
  const schedule = { limits: [{ from: "09:00", to: "18:00", bytesPerSecond: 256 * 1024 }, { from: "22:00", to: "23:00", bytesPerSecond: 0 }] };
  await withManager(schedule, local(14, 8, 59, 59), async (manager, clock) => {
    manager.updateSettings({ globalSpeedLimit: 2 * MB });
    manager.tick();
    assert.deepEqual([manager.speedLimit, manager.limitScheduled, manager.throttle.rate], [2 * MB, false, 2 * MB]);
    clock.now = local(14, 9);
    manager.tick();
    assert.deepEqual([manager.speedLimit, manager.limitScheduled, manager.throttle.rate], [256 * 1024, true, 256 * 1024]);
    manager.updateSettings({ globalSpeedLimit: 0 }); // set by hand during the hours
    manager.tick();
    assert.deepEqual([manager.speedLimit, manager.limitScheduled, manager.throttle.rate], [0, false, 0]);
    clock.now = local(14, 22);
    manager.tick();
    assert.deepEqual([manager.speedLimit, manager.limitScheduled], [0, true]);
    manager.updateSettings({ globalSpeedLimit: MB });
    clock.now = local(15, 9);
    manager.tick();
    assert.deepEqual([manager.speedLimit, manager.limitScheduled, manager.throttle.rate], [256 * 1024, true, 256 * 1024]);
    manager.updateSettings({ maxConcurrent: 2 }); // another setting: the scheduled limit stays
    assert.equal(manager.limitScheduled, true);
    clock.now = local(15, 18);
    manager.tick();
    assert.deepEqual([manager.speedLimit, manager.limitScheduled, manager.throttle.rate], [MB, false, MB]);
  });
});
