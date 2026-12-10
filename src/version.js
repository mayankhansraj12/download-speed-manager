// The version of this checkout, read from package.json at runtime so no other file repeats it.
import { readFileSync } from "node:fs";

export const VERSION = JSON.parse(readFileSync(new URL("../package.json", import.meta.url), "utf8")).version;
