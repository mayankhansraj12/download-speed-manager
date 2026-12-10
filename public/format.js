// Byte sizes for the web page and the CLI (the extension keeps its own copy, checked by a test).
// Three significant digits with zeros kept ("6.00 MB", "6.03 MB", "10.0 MB", "100 MB"), so the text
// keeps its width while a number changes. The decimals are chosen after rounding, and a value that
// rounds to 1024 moves to the next unit, so "10.00 KB", "100.0 MB" and "1024 KB" can't appear.
const UNITS = ["B", "KB", "MB", "GB", "TB"];

export function formatBytes(bytes) {
  if (bytes === null || bytes === undefined) return "?";
  let value = Math.max(0, Number(bytes) || 0);
  if (value < 1024) return `${Math.round(value)} B`;
  let unit = 0;
  for (;;) {
    value /= 1024;
    unit++;
    const decimals = value < 9.995 ? 2 : value < 99.95 ? 1 : 0;
    const text = value.toFixed(decimals);
    if (Number(text) < 1024 || unit === UNITS.length - 1) return `${text} ${UNITS[unit]}`;
  }
}
