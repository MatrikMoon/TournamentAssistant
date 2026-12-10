#!/usr/bin/env node
// Keeps TournamentAssistant's version numbers in one place, versions.json, and works out what a release bumps.
//
//   node .github/scripts/versions.mjs check
//       Fails if any file disagrees with versions.json (or the websocket client's version in the
//       TournamentAssistantClient submodule).
//   node .github/scripts/versions.mjs stamp [--set '{"plugin":"1.6.1"}']
//       Optionally updates versions.json, then writes its versions into every file that carries one.
//   node .github/scripts/versions.mjs plan --version 1.6.1 [--since <ref>] [--components auto|plugin,ui]
//                                          [--summary <file>] [--output <file>]
//       Works out which pieces changed since the last v* tag (or --since) and prints what a release of
//       --version would bump. --summary appends the plan as Markdown, --output writes versions=, tag= and
//       bumped= lines (both are meant for $GITHUB_STEP_SUMMARY and $GITHUB_OUTPUT).
//
// Version codes are major*1000 + minor*100 + patch*10 (1.3.3 -> 1330), so minor and patch must stay below 10.
//
// The server accepts a client only if the client's version code is exactly the one compiled into the server
// (TournamentAssistantServer/PacketHandlers/Requests.cs), so any client bump also means redeploying the server.
// PC plugin, Quest standalone and MockClient all connect as players and share the plugin's code.

import { execFileSync } from "node:child_process";
import { appendFileSync, existsSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..", "..");
const versionsFile = join(root, "versions.json");
const constants = "TournamentAssistantShared/Constants.cs";

// Each target is a regex whose first group is the text before the value and whose second group is the value.
// Every target must match exactly once.
const version = (file, re) => ({ file, re, format: "version" });
const code = (file, re) => ({ file, re, format: "code" });
const assemblyVersion = (file, re) => ({ file, re, format: "assembly" });

const components = {
  plugin: {
    title: "Plugin (PC, Quest, MockClient)",
    // Paths whose changes bump this piece. A path without a trailing slash is a file or a submodule.
    paths: [
      "TournamentAssistant/",
      "TournamentAssistantStandalone/",
      "TournamentAssistantShared/",
      "TournamentAssistantProtos",
      "TARF/tarf.proto",
      "Directory.Build.props",
    ],
    targets: [
      version(constants, /(PLUGIN_VERSION = ")([^"]+)/),
      code(constants, /(PLUGIN_VERSION_CODE = )(\d+)/),
      version("TournamentAssistant/manifest.json", /^( {2}"version": ")([^"]+)/m),
      version("TournamentAssistantStandalone/qpm.json", /("info": \{[^{}]*?"version": ")([^"]+)/),
      version("TournamentAssistantStandalone/qpm.shared.json", /("info": \{[^{}]*?"version": ")([^"]+)/),
      version("TournamentAssistantStandalone/mod.template.json", /^( {2}"version": ")([^"]+)/m),
      code("TournamentAssistantStandalone/include/TA/Constants.hpp", /(kClientVersion = )(\d+)/),
      version("MockClient/src/protocol.ts", /(mockClientVersion = ")([^"]+)/),
      code("MockClient/src/protocol.ts", /(mockClientVersionCode = )(\d+)/),
    ],
  },
  server: {
    title: "Server",
    paths: [
      "TournamentAssistantServer/",
      "TournamentAssistantShared/",
      "TournamentAssistantDiscordBot/",
      "TournamentAssistantProtos",
      "Directory.Build.props",
      ".dockerignore",
    ],
    targets: [
      version(constants, /(SERVER_VERSION = ")([^"]+)/),
      code(constants, /(SERVER_VERSION_CODE = )(\d+)/),
      version("TournamentAssistantServer/TournamentAssistantServer.csproj", /(<Version>)([^<]+)/),
      assemblyVersion("TournamentAssistantServer/TournamentAssistantServer.csproj", /(<AssemblyVersion>)([^<]+)/),
      assemblyVersion("TournamentAssistantServer/TournamentAssistantServer.csproj", /(<FileVersion>)([^<]+)/),
    ],
  },
  ui: {
    title: "UI (website and desktop app)",
    paths: ["TournamentAssistantUI/", "TournamentAssistantClient", "TournamentAssistantProtos"],
    targets: [
      version(constants, /(TAUI_VERSION = ")([^"]+)/),
      code(constants, /(TAUI_VERSION_CODE = )(\d+)/),
      version("TournamentAssistantUI/package.json", /^( {2}"version": ")([^"]+)/m),
      version("TournamentAssistantUI/package-lock.json", /^( {2}"version": ")([^"]+)/m),
      version("TournamentAssistantUI/package-lock.json", /("": \{[^{}]*?"version": ")([^"]+)/),
      version("TournamentAssistantUI/src-tauri/tauri.conf.json", /("package": \{[^{}]*?"version": ")([^"]+)/),
      version("TournamentAssistantUI/src-tauri/Cargo.toml", /^(version = ")([^"]+)/m),
      version("TournamentAssistantUI/src-tauri/Cargo.lock", /(name = "taui"\r?\nversion = ")([^"]+)/),
      version("TournamentAssistantUI/src/lib/constants.ts", /(versionName = ")([^"]+)/),
      code("TournamentAssistantUI/src/lib/constants.ts", /(versionCode = )(\d+)/),
    ],
  },
};

// The websocket client (TournamentAssistantClient) lives in its own repository, so it is never bumped here: the
// server's expectation is synced to whatever version the submodule declares.
const websocket = {
  title: "Websocket client (submodule, synced)",
  source: version("TournamentAssistantClient/src/constants.ts", /(export const version = ")([^"]+)/),
  targets: [
    version(constants, /(WEBSOCKET_VERSION = ")([^"]+)/),
    code(constants, /(WEBSOCKET_VERSION_CODE = )(\d+)/),
  ],
};

// ---------------------------------------------------------------------------------------------------------------

class Failure extends Error {}

function parseVersion(text) {
  const match = /^(\d+)\.(\d+)\.(\d+)$/.exec(text ?? "");
  if (!match) throw new Failure(`"${text}" is not a version like 1.6.1`);
  const parts = match.slice(1).map(Number);
  if (parts[1] > 9 || parts[2] > 9) {
    throw new Failure(`${text}: minor and patch must be 0-9, because version codes are major*1000 + minor*100 + patch*10`);
  }
  return parts;
}

const compareVersions = (a, b) => {
  const [x, y] = [parseVersion(a), parseVersion(b)];
  return x[0] - y[0] || x[1] - y[1] || x[2] - y[2];
};

function render(format, text) {
  const [major, minor, patch] = parseVersion(text);
  if (format === "code") return String(major * 1000 + minor * 100 + patch * 10);
  if (format === "assembly") return `${text}.0`;
  return text;
}

// Files are read and written as raw text so line endings, indentation and a UTF-8 BOM survive untouched.
const files = new Map();
function load(file) {
  if (!files.has(file)) {
    const path = join(root, file);
    if (!existsSync(path)) throw new Failure(`${file} does not exist`);
    const raw = readFileSync(path, "utf8");
    const bom = raw.startsWith("﻿");
    files.set(file, { bom, text: bom ? raw.slice(1) : raw, original: raw });
  }
  return files.get(file);
}

function locate(target) {
  const { text } = load(target.file);
  const all = [...text.matchAll(new RegExp(target.re.source, target.re.flags.replace("g", "") + "g"))];
  if (all.length !== 1) throw new Failure(`${target.file}: expected ${target.re} to match once, it matched ${all.length} times`);
  return all[0];
}

const read = (target) => locate(target)[2];

function write(target, value) {
  const entry = load(target.file);
  const match = locate(target);
  const start = match.index + match[1].length;
  entry.text = entry.text.slice(0, start) + value + entry.text.slice(start + match[2].length);
}

function save() {
  const changed = [];
  for (const [file, entry] of files) {
    const raw = (entry.bom ? "﻿" : "") + entry.text;
    if (raw !== entry.original) {
      writeFileSync(join(root, file), raw, "utf8");
      changed.push(file);
    }
  }
  return changed;
}

function readVersions() {
  const data = JSON.parse(readFileSync(versionsFile, "utf8"));
  for (const name of Object.keys(components)) parseVersion(data[name]);
  return data;
}

function websocketVersion() {
  if (!existsSync(join(root, websocket.source.file))) return null; // Submodule not checked out.
  const value = read(websocket.source);
  parseVersion(value);
  return value;
}

// Every [target, wanted value] pair implied by the given versions.
function expectations(versions) {
  const pairs = [];
  for (const [name, component] of Object.entries(components)) {
    for (const target of component.targets) pairs.push([target, render(target.format, versions[name])]);
  }
  const client = websocketVersion();
  if (client) for (const target of websocket.targets) pairs.push([target, render(target.format, client)]);
  return pairs;
}

const git = (...args) => execFileSync("git", args, { cwd: root, encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] }).trim();

function args(argv) {
  const options = {};
  for (let i = 0; i < argv.length; i++) {
    if (!argv[i].startsWith("--")) throw new Failure(`unexpected argument ${argv[i]}`);
    options[argv[i].slice(2)] = argv[i + 1] ?? "";
    i++;
  }
  return options;
}

// ---------------------------------------------------------------------------------------------------------------

function check() {
  const problems = expectations(readVersions())
    .map(([target, wanted]) => [target, wanted, read(target)])
    .filter(([, wanted, actual]) => wanted !== actual)
    .map(([target, wanted, actual]) => `  ${target.file}: ${actual} (expected ${wanted}, matched by ${target.re})`);
  if (!websocketVersion()) console.warn("warning: TournamentAssistantClient is not checked out; websocket version not checked");
  if (problems.length) {
    throw new Failure(
      `these files disagree with versions.json:\n${problems.join("\n")}\n` +
        "Edit versions.json rather than the files, then run: node .github/scripts/versions.mjs stamp",
    );
  }
  console.log("All version numbers agree with versions.json.");
}

function stamp({ set }) {
  const versions = readVersions();
  if (set) {
    for (const [name, value] of Object.entries(JSON.parse(set))) {
      if (!(name in components)) throw new Failure(`unknown piece "${name}" (known: ${Object.keys(components).join(", ")})`);
      parseVersion(value);
      versions[name] = value;
    }
    const before = readFileSync(versionsFile, "utf8");
    const after = JSON.stringify(versions, null, 2) + "\n";
    if (after !== before) writeFileSync(versionsFile, after, "utf8");
  }
  for (const [target, wanted] of expectations(versions)) write(target, wanted);
  if (!websocketVersion()) console.warn("warning: TournamentAssistantClient is not checked out; websocket version left as it is");
  const changed = save();
  console.log(changed.length ? `Updated:\n  ${changed.join("\n  ")}` : "Every file already had these versions.");
}

function plan({ version: wanted, since, components: chosen, summary, output }) {
  parseVersion(wanted);
  const explicit = chosen && chosen !== "auto" ? chosen.split(",").map((s) => s.trim()).filter(Boolean) : null;
  for (const name of explicit ?? []) {
    if (!(name in components)) throw new Failure(`unknown piece "${name}" (known: ${Object.keys(components).join(", ")})`);
  }
  const tag = `v${wanted}`;
  if (git("tag", "--list", tag)) throw new Failure(`tag ${tag} already exists`);
  check(); // A hand-edited version would otherwise be silently overwritten by the release.

  const current = readVersions();
  let base = since || null;
  if (!base) {
    try {
      base = git("describe", "--tags", "--abbrev=0", "--match", "v[0-9]*", "HEAD");
    } catch {
      base = null; // No release yet.
    }
  }
  const changedFiles = base ? git("diff", "--name-only", "--no-renames", base, "HEAD").split("\n").filter(Boolean) : null;
  const touches = (path) => (file) => (path.endsWith("/") ? file.startsWith(path) : file === path || file.startsWith(path + "/"));


  const rows = [];
  const next = Object.fromEntries(Object.keys(components).map((name) => [name, current[name]]));
  for (const [name, component] of Object.entries(components)) {
    let reason;
    if (explicit) {
      reason = explicit.includes(name) ? "chosen when the release was started" : null;
    } else if (!changedFiles) {
      reason = "first release (no earlier v* tag)";
    } else {
      const hits = changedFiles.filter((file) => component.paths.some((path) => touches(path)(file)));
      reason = hits.length ? hits.slice(0, 3).map((f) => `\`${f}\``).join(", ") + (hits.length > 3 ? ` and ${hits.length - 3} more` : "") : null;
    }
    if (reason) {
      if (compareVersions(wanted, current[name]) <= 0) {
        throw new Failure(`${component.title} is already at ${current[name]}; ${wanted} must be newer`);
      }
      next[name] = wanted;
    }
    rows.push({ title: component.title, from: current[name], to: next[name], reason });
  }

  const notes = [];
  const client = websocketVersion();
  const serverExpects = read(websocket.targets[0]);
  if (client && client !== serverExpects) {
    rows.push({ title: websocket.title, from: serverExpects, to: client, reason: "the submodule declares a different version" });
  } else if (client) {
    rows.push({ title: websocket.title, from: client, to: client, reason: null });
    if (changedFiles?.includes("TournamentAssistantClient")) {
      notes.push("The TournamentAssistantClient submodule changed but still says " + client + ". Bump it in its own repository if the change matters to the server.");
    }
  } else {
    notes.push("TournamentAssistantClient is not checked out, so the websocket client's version was not checked.");
  }

  const bumped = Object.keys(components).filter((name) => next[name] !== current[name]);
  const clientMoved = rows.some((row) => row.title !== components.server.title && row.from !== row.to);
  if (!rows.some((row) => row.from !== row.to)) {
    throw new Failure(`nothing to release: no piece changed since ${base}. Pass --components to choose pieces anyway.`);
  }
  if (clientMoved && !bumped.includes("server")) {
    notes.push(
      `The server stays at ${current.server} but must be rebuilt and redeployed: it only accepts clients whose version ` +
        "matches the one compiled into it, so until then the new clients cannot connect.",
    );
  }

  const lines = [
    `## Release ${tag}`,
    "",
    base ? `Compared with \`${base}\`.` : "No earlier release tag, so every piece is included.",
    "",
    "| Piece | Version | Why |",
    "| --- | --- | --- |",
    ...rows.map((row) =>
      row.from === row.to ? `| ${row.title} | ${row.from} (unchanged) | |` : `| ${row.title} | ${row.from} → **${row.to}** | ${row.reason} |`,
    ),
    ...(notes.length ? ["", ...notes.map((note) => `> ${note}`)] : []),
    "",
  ];
  console.log(lines.join("\n"));
  if (summary) appendFileSync(summary, lines.join("\n") + "\n");
  if (output) appendFileSync(output, `versions=${JSON.stringify(next)}\ntag=${tag}\nbumped=${bumped.join(",")}\n`);
}

// ---------------------------------------------------------------------------------------------------------------

const [command, ...rest] = process.argv.slice(2);
try {
  const options = args(rest);
  if (command === "check") check();
  else if (command === "stamp") stamp(options);
  else if (command === "plan") plan(options);
  else throw new Failure("usage: versions.mjs check | stamp [--set <json>] | plan --version <x.y.z> [--since <ref>] [--components auto|a,b]");
} catch (error) {
  if (!(error instanceof Failure)) throw error;
  console.error(`error: ${error.message}`);
  process.exit(1);
}
