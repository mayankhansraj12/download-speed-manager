// The schedule's arithmetic: a daily start, a daily stop, and speed limits by time of day.
//
// Every time here is local time as the wall clock shows it, kept as the number a UTC clock would give for the same
// reading ("wall milliseconds"). That makes a day always 24 hours long, so a daylight-saving change needs no rule of
// its own: a time the clock skips is due as soon as the clock is past it, and a time the clock shows twice is one time.

const MINUTE = 60_000;
const DAY = 24 * 60 * MINUTE;
const badRequest = (message) => Object.assign(new Error(message), { status: 400 });

/** What the wall clock shows at `date`, as wall milliseconds. */
export const wallClock = (date) =>
  Date.UTC(date.getFullYear(), date.getMonth(), date.getDate(), date.getHours(), date.getMinutes(), date.getSeconds());

/** "01:00" → 60. Null for anything that isn't a time of day. */
export function minutesOf(text) {
  if (typeof text !== "string" || text.length > 8) return null; // short before the pattern: nothing long is ever matched
  const match = /^([01]?\d|2[0-3]):([0-5]\d)$/.exec(text.trim());
  return match ? Number(match[1]) * 60 + Number(match[2]) : null;
}

/** 60 → "01:00". */
export const timeText = (minutes) => `${String(Math.floor(minutes / 60)).padStart(2, "0")}:${String(minutes % 60).padStart(2, "0")}`;

/** Wall milliseconds → "2026-12-14T01:00", and back. This is how what was dealt with is saved. */
export const stamp = (wall) => new Date(wall).toISOString().slice(0, 16);
// Strict: Date.parse alone reads "nonsense:00Z" as a date.
export const unstamp = (text) => (typeof text === "string" && /^\d{4}-\d\d-\d\dT\d\d:\d\d$/.test(text) ? Date.parse(`${text}:00Z`) : null);

const onDay = (wall, minutes) => Math.floor(wall / DAY) * DAY + minutes * MINUTE;
const recent = (minutes, now) => (onDay(now, minutes) <= now ? onDay(now, minutes) : onDay(now, minutes) - DAY);

/**
 * Check a schedule that came from the API or the saved list, and return it in the one form the engine keeps:
 * { start, stop, limits: [{ from, to, bytesPerSecond }], lateStartMinutes }, times as "HH:MM", null for "not set".
 */
export function normalizeSchedule(input = {}) {
  if (input === null || typeof input !== "object" || Array.isArray(input)) throw badRequest("schedule must be an object");
  const time = (value, name) => {
    if (value === null || value === undefined || value === "") return null;
    const minutes = minutesOf(value);
    if (minutes === null) throw badRequest(`${name} must be a time such as "01:00"`);
    return timeText(minutes);
  };
  const start = time(input.start, "schedule.start");
  const stop = time(input.stop, "schedule.stop");
  if (start !== null && start === stop) throw badRequest("schedule.start and schedule.stop can't be the same time");
  if (input.limits !== undefined && !Array.isArray(input.limits)) throw badRequest("schedule.limits must be a list");
  if ((input.limits ?? []).length > 8) throw badRequest("schedule.limits can hold 8 limits at most");
  const limits = (input.limits ?? []).map((rule, i) => {
    const from = time(rule?.from, `schedule.limits[${i}].from`);
    const to = time(rule?.to, `schedule.limits[${i}].to`);
    if (from === null || to === null) throw badRequest(`schedule.limits[${i}] needs "from" and "to"`);
    return { from, to, bytesPerSecond: Math.max(0, Math.round(Number(rule.bytesPerSecond) || 0)) };
  });
  const late = Number(input.lateStartMinutes);
  return { start, stop, limits, lateStartMinutes: Number.isFinite(late) && late >= 1 ? Math.round(late) : 60 };
}

/** The most recent start at or before `now`, or null when no start is set. */
export const startDue = (schedule, now) => (schedule.start === null ? null : recent(minutesOf(schedule.start), now));

/** The stop that belongs to a start: the first stop time after it. */
export function stopFor(schedule, start) {
  if (schedule.stop === null) return null;
  const sameDay = onDay(start, minutesOf(schedule.stop));
  return sameDay > start ? sameDay : sameDay + DAY;
}

/** The most recent stop at or before `now`, or null. */
export function stopDue(schedule, now) {
  if (schedule.stop === null) return null;
  if (schedule.start === null) return recent(minutesOf(schedule.stop), now);
  // A stop follows its start by less than a day, so it is the stop of the latest start, or of the one before.
  const latest = startDue(schedule, now);
  for (const start of [latest, latest - DAY]) {
    const stop = stopFor(schedule, start);
    if (stop <= now) return stop;
  }
  return null;
}

/** The limit rule in force at `now`: the first that covers it, or null. A rule that ends at or before its beginning runs past midnight. */
export function limitAt(limits, now) {
  const minute = Math.floor((((now % DAY) + DAY) % DAY) / MINUTE);
  for (const rule of limits) {
    const [from, to] = [minutesOf(rule.from), minutesOf(rule.to)];
    if (from === to || (from < to ? minute >= from && minute < to : minute >= from || minute < to)) return rule;
  }
  return null;
}
