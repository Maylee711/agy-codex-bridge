/**
 * DeepSeek Harness native Cordis plugin for agy-codex-bridge (v3.5.0).
 *
 * Registers the Windows native tri-backend MCP bridge (`agy-codex-bridge.exe mcp`,
 * 11 MCP tools) via `ctx.mcpManager.register()` and the `ai-bridge` skill
 * (including the 4 Iron Laws) via `ctx.skills.register()`.
 *
 * Purely reversible: disabling or uninstalling this bundle cleanly unmounts the
 * MCP server and skill without mutating external host configurations on disk.
 * Users may optionally run the bundled `scripts/sync-hosts.ps1` to synchronize
 * the exact same bridge executable and rules to local Antigravity and Codex.
 */
import { existsSync, readFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

let Schema = null;
try {
  const mod = await import("@deepseek-ai/schemastery");
  Schema = mod.default ?? mod;
} catch {
  Schema = null;
}

const PACKAGE_ROOT = fileURLToPath(new URL("../", import.meta.url));
const BUNDLED_EXE = join(PACKAGE_ROOT, "bin", "agy-codex-bridge.exe");
const SKILL_DIR = join(PACKAGE_ROOT, "skill");
const SKILL_FILE = join(SKILL_DIR, "SKILL.md");
const SYNC_SCRIPT = join(PACKAGE_ROOT, "scripts", "sync-hosts.ps1");

export const name = "dsh-agy-codex-bridge";
export const PLUGIN_VERSION = "3.5.0";
export const SKILL_NAME = "ai-bridge";
export const SKILL_DESCRIPTION =
  "Bridge v3.5.0 tri-backend collaboration across DeepSeek Harness, OpenAI Codex, and Google Antigravity with native low-to-high efforts, single-round review gate, pairwise fallback, and silent progress.";

export const Config = Schema
  ? Schema.object({
      bridgeExePath: Schema.string()
        .default("")
        .description(
          "Optional custom path to agy-codex-bridge.exe. Leave empty to use the prebuilt binary bundled with this plugin."
        ),
      serverName: Schema.string()
        .default("agy_codex_bridge")
        .description("MCP server name registered in DSH mcpManager."),
      enableSkill: Schema.boolean()
        .default(true)
        .description("Register the built-in ai-bridge skill (v3.5.0 Four Iron Laws) into DSH."),
      startupTimeoutMs: Schema.number()
        .min(1000)
        .max(120000)
        .default(30000)
        .description("MCP stdio startup timeout in milliseconds."),
      toolCallTimeoutMs: Schema.number()
        .min(5000)
        .max(3600000)
        .default(960000)
        .description("MCP tool call timeout in milliseconds."),
    })
  : undefined;

/**
 * Resolve agy-codex-bridge.exe in priority order:
 * 1. Explicit plugin config `bridgeExePath`
 * 2. Prebuilt binary bundled inside this plugin package (`bin/agy-codex-bridge.exe`)
 * 3. Standard user installation (`%LOCALAPPDATA%\agy-codex-bridge\bin\agy-codex-bridge.exe`)
 */
export function resolveBridgeExecutable(configuredPath = "") {
  const trimmed = String(configuredPath ?? "").trim();
  if (trimmed.length > 0) {
    const abs = resolve(trimmed);
    return existsSync(abs) ? abs : null;
  }
  if (existsSync(BUNDLED_EXE)) {
    return BUNDLED_EXE;
  }
  const localAppData = process.env.LOCALAPPDATA || "";
  if (localAppData) {
    const std = join(localAppData, "agy-codex-bridge", "bin", "agy-codex-bridge.exe");
    if (existsSync(std)) return std;
  }
  return null;
}

function stripFrontmatter(markdown) {
  const text = String(markdown ?? "");
  const m = text.match(/^---\r?\n[\s\S]*?\r?\n---\r?\n?/);
  return m ? text.slice(m[0].length).trimStart() : text;
}

export function buildSkillMarkdown(exePath) {
  let body = "";
  try {
    body = stripFrontmatter(readFileSync(SKILL_FILE, "utf8"));
  } catch {
    body = "# AI Bridge v3.5.0\n\nUse the registered `agy_codex_bridge` MCP tools to collaborate with installed Codex and Antigravity backends.";
  }

  if (!exePath) {
    const notice = [
      "## Setup Required (`agy-codex-bridge.exe` not found)",
      "",
      "The Windows native binary `agy-codex-bridge.exe` was not found inside this plugin package (for example, if installed from source without the prebuilt GitHub Release tarball).",
      "1. Install the prebuilt tarball from GitHub Releases (`dsh-agy-codex-bridge-3.5.0.tgz`), OR",
      "2. Build `packages/bridge-core/build.ps1` and set `bridgeExePath` in the `dsh-agy-codex-bridge` plugin settings.",
      "",
    ].join("\n");
    return notice + body;
  }

  const syncHint = [
    "",
    "---",
    "",
    "## Tri-Host Sync Helper",
    "",
    `- Active Bridge Binary: \`${exePath}\``,
    `- To synchronize this exact bridge version and v3.5.0 rules to local Antigravity and Codex installations on demand (only detected hosts are updated; missing hosts are skipped safely):`,
    `  \`powershell -NoProfile -ExecutionPolicy Bypass -File "${SYNC_SCRIPT}" -BridgeExe "${exePath}"\``,
    "",
  ].join("\n");

  return body + syncHint;
}

function logInfo(ctx, msg) {
  ctx?.logger?.info?.(msg);
}

function logWarn(ctx, msg) {
  if (typeof ctx?.logger?.warn === "function") ctx.logger.warn(msg);
  else ctx?.logger?.info?.(msg);
}

function makeIdempotent(fn) {
  let done = false;
  return () => {
    if (done) return;
    done = true;
    if (typeof fn === "function") {
      try {
        return fn();
      } catch {}
    }
  };
}

function tryRegisterSkillOnCtx(targetCtx, content) {
  const skills = targetCtx?.skills ?? targetCtx?.get?.("skills");
  if (!skills || typeof skills.register !== "function") {
    return { ok: false, pending: true, dispose: () => {} };
  }
  try {
    const rawDispose = skills.register({
      name: SKILL_NAME,
      description: SKILL_DESCRIPTION,
      content,
      source: "bundled",
      resourceBase: {
        kind: "directory",
        path: SKILL_DIR,
      },
    });
    if (typeof rawDispose !== "function") {
      logWarn(
        targetCtx,
        `dsh-agy-codex-bridge: skills.register("${SKILL_NAME}") did not return a disposer; treating managed skill registration as unconfirmed.`
      );
      return { ok: false, pending: false, dispose: () => {} };
    }
    return { ok: true, pending: false, dispose: makeIdempotent(rawDispose) };
  } catch (err) {
    logWarn(
      targetCtx,
      `dsh-agy-codex-bridge: skill registration skipped (${err instanceof Error ? err.message : String(err)})`
    );
    return { ok: false, pending: false, dispose: () => {} };
  }
}

function armAgentScopedSkill(ctx, content) {
  const registrations = new Map();
  const pendingDisposals = new Set();
  let active = true;

  // Cleanup must continue even if one independent disposer rejects.
  const cleanupSafely = async (fn) => {
    try { await fn(); } catch {}
  };

  const disposeAgent = (agent) => {
    const entry = registrations.get(agent);
    if (!entry) return;
    registrations.delete(agent);
    const pending = cleanupSafely(entry.dispose);
    pendingDisposals.add(pending);
    void pending.finally(() => pendingDisposals.delete(pending));
    return pending;
  };

  const disposeAll = async () => {
    for (const agent of [...registrations.keys()].reverse()) {
      await cleanupSafely(() => disposeAgent(agent));
    }
    await Promise.all([...pendingDisposals]);
  };

  // Cordis 4 returns a Fiber from inject(), not a function.
  const stopInjection = (handle) => {
    if (typeof handle === "function") return makeIdempotent(handle);
    if (handle && typeof handle.dispose === "function") {
      return makeIdempotent(() => handle.dispose());
    }
    return () => {};
  };

  const registerForAgent = (agent) => {
    if (!active || !agent || !agent.ctx || registrations.has(agent)) return;

    if (typeof agent.ctx.inject === "function") {
      const state = {
        cancelled: false,
        generation: 0,
        currentDispose: () => {},
        stopInject: () => {},
        dispose: () => {},
      };
      state.dispose = makeIdempotent(async () => {
        state.cancelled = true;
        ++state.generation;
        const current = state.currentDispose;
        state.currentDispose = () => {};
        // Skill registration and its disposer are synchronous; detach before
        // asynchronous Fiber teardown so late callbacks cannot revive a scope.
        try { current(); } catch {}
        await cleanupSafely(state.stopInject);
      });
      registrations.set(agent, state);

      const rawStop = agent.ctx.inject(["skills"], (injectedAgentCtx) => {
        if (!active || state.cancelled) return;
        const generation = ++state.generation;
        const previous = state.currentDispose;
        state.currentDispose = () => {};
        try { previous(); } catch {}
        // Guard synchronous re-entrancy as well as late callbacks.
        if (!active || state.cancelled || generation !== state.generation) return;
        const res = tryRegisterSkillOnCtx(injectedAgentCtx, content);
        if (!res.ok) return;
        if (!active || state.cancelled || generation !== state.generation) {
          res.dispose();
          return;
        }
        const scopedDispose = makeIdempotent(() => {
          try { res.dispose(); }
          finally {
            if (state.currentDispose === scopedDispose) {
              state.currentDispose = () => {};
            }
          }
        });
        state.currentDispose = scopedDispose;
        if (typeof injectedAgentCtx?.effect === "function") {
          try { injectedAgentCtx.effect(() => scopedDispose); }
          catch (err) {
            scopedDispose();
            logWarn(injectedAgentCtx, "dsh-agy-codex-bridge: scoped skill effect registration failed");
          }
        }
      });
      state.stopInject = stopInjection(rawStop);
      // A synchronous callback may have disposed the agent before inject returned.
      if (state.cancelled) void cleanupSafely(state.stopInject);
      return;
    }

    const immediate = tryRegisterSkillOnCtx(agent.ctx, content);
    if (immediate.ok) {
      registrations.set(agent, { dispose: immediate.dispose });
    }
  };

  const syncExistingAgents = (targetCtx) => {
    const agents = targetCtx?.agents ?? targetCtx?.get?.("agents");
    if (agents && typeof agents.list === "function") {
      for (const agent of agents.list()) registerForAgent(agent);
    }
  };

  let stopCreated = () => {};
  let stopDisposed = () => {};
  if (typeof ctx?.on === "function") {
    stopCreated = makeIdempotent(
      ctx.on("agent/created", ({ agent }) => {
        registerForAgent(agent);
        return undefined;
      })
    );
    stopDisposed = makeIdempotent(
      ctx.on("agent/disposed", ({ agent }) => {
        void cleanupSafely(() => disposeAgent(agent));
        return undefined;
      })
    );
  }

  // Never access agents on a real Cordis root outside its injection context.
  let stopAgentsInjection = () => {};
  if (typeof ctx?.inject === "function") {
    stopAgentsInjection = stopInjection(ctx.inject(["agents"], (injected) => {
      if (!active) return;
      syncExistingAgents(injected);
      if (typeof injected.effect === "function") {
        injected.effect(() => disposeAll);
      }
    }));
  } else {
    syncExistingAgents(ctx);
  }

  return makeIdempotent(async () => {
    active = false;
    await cleanupSafely(stopDisposed);
    await cleanupSafely(stopCreated);
    await cleanupSafely(stopAgentsInjection);
    await disposeAll();
    registrations.clear();
  });
}
export function apply(ctx, config = {}) {
  if (process.platform !== "win32") {
    logWarn(ctx, "dsh-agy-codex-bridge: Windows native bridge requires win32; skipping registration on " + process.platform);
    return;
  }

  const serverName = String(config.serverName || "agy_codex_bridge").trim() || "agy_codex_bridge";
  const enableSkill = config.enableSkill !== false;
  const startupTimeoutMs = Number.isFinite(Number(config.startupTimeoutMs)) ? Number(config.startupTimeoutMs) : 30000;
  const toolCallTimeoutMs = Number.isFinite(Number(config.toolCallTimeoutMs)) ? Number(config.toolCallTimeoutMs) : 960000;
  const exePath = resolveBridgeExecutable(config.bridgeExePath);

  const disposers = [];
  if (typeof ctx?.effect === "function") {
    ctx.effect(() => async () => {
      for (const dispose of [...disposers].reverse()) {
        try { await dispose(); } catch {}
      }
      disposers.length = 0;
    });
  }

  if (exePath) {
    const mountMcp = (targetCtx) => {
      const mgr = targetCtx?.mcpManager ?? targetCtx?.get?.("mcpManager");
      if (!mgr || typeof mgr.register !== "function") return () => {};
      try {
        const rawDispose = mgr.register(serverName, {
          transport: "stdio",
          command: exePath,
          args: ["mcp"],
          startupTimeoutMs,
          toolCallTimeoutMs,
          toolLoading: "eager",
        });
        if (typeof rawDispose !== "function") {
          logWarn(
            targetCtx,
            `dsh-agy-codex-bridge: mcpManager.register("${serverName}") did not return a disposer; unload cleanup may rely on Cordis fiber scope.`
          );
          return () => {};
        }
        logInfo(targetCtx, `dsh-agy-codex-bridge: registered MCP server "${serverName}" -> ${exePath}`);
        return makeIdempotent(rawDispose);
      } catch (err) {
        logWarn(
          targetCtx,
          `dsh-agy-codex-bridge: could not register MCP server "${serverName}" (${err instanceof Error ? err.message : String(err)}). ` +
            "If a manual mcp-agy-codex-bridge row already exists in cordis.patch.yml, remove or disable one to avoid duplicate registration."
        );
        return () => {};
      }
    };

    if (typeof ctx?.inject === "function") {
      ctx.inject(["mcpManager"], (injected) => {
        const dispose = mountMcp(injected);
        if (typeof injected.effect === "function") injected.effect(() => dispose);
        else disposers.push(dispose);
      });
    } else {
      disposers.push(mountMcp(ctx));
    }
  } else {
    logWarn(
      ctx,
      "dsh-agy-codex-bridge: agy-codex-bridge.exe not found. Install the prebuilt Release tarball or set bridgeExePath in plugin settings."
    );
  }

  if (enableSkill) {
    const skillMarkdown = buildSkillMarkdown(exePath);
    if (typeof ctx?.inject === "function") {
      ctx.inject(["skills"], (injected) => {
        const res = tryRegisterSkillOnCtx(injected, skillMarkdown);
        if (res.ok) {
          if (typeof injected.effect === "function") injected.effect(() => res.dispose);
          else disposers.push(res.dispose);
        }
      });
    } else {
      const res = tryRegisterSkillOnCtx(ctx, skillMarkdown);
      if (res.ok) disposers.push(res.dispose);
    }
    disposers.push(armAgentScopedSkill(ctx, skillMarkdown));
  }
}

export { BUNDLED_EXE, PACKAGE_ROOT, SKILL_DIR, SYNC_SCRIPT };
