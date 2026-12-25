#!/usr/bin/env node
/*
 * Safe UTF-8 (no BOM) atomic reader/updater for D:/APP/omp-monitor/config.json.
 *
 * Preserves all existing keys, ordering, and explanatory notes while validating
 * the runtime rescue policy fields exposed in the WinForms Settings view.
 */
'use strict';

const fs = require('fs');
const path = require('path');

const APP_DIR = __dirname;
const DEFAULT_CONFIG_PATH = path.join(APP_DIR, 'config.json');
const DEFAULT_ORCA_CLI = path.join('D:', 'APP', 'Orca', 'resources', 'bin', 'orca.exe');

function intInRange(value, min, max, fallback) {
  const n = Number(value);
  if (!Number.isInteger(n) || n < min || n > max) return fallback;
  return n;
}

function normalizePolicy(cfg) {
  const c = cfg && typeof cfg === 'object' ? cfg : {};
  return {
    desktopRescueEnabled: c.desktopRescueEnabled !== false,
    orcaEnabled: c.orcaEnabled !== false,
    orcaRescueEnabled: c.orcaRescueEnabled === true,
    judgeEnabled: c.judgeEnabled !== false,
    dryRun: c.dryRun === true,
    maxConsecutive: intInRange(c.maxConsecutive, 1, 20, 3),
    maxSendsPerWindow: intInRange(c.maxSendsPerWindow, 1, 100, 12),
    orcaCliPath: typeof c.orcaCliPath === 'string' && c.orcaCliPath.trim()
      ? c.orcaCliPath.trim()
      : DEFAULT_ORCA_CLI,
  };
}

function readConfigRaw(configPath = DEFAULT_CONFIG_PATH) {
  const raw = fs.readFileSync(configPath, 'utf8').replace(/^\uFEFF/, '');
  return JSON.parse(raw);
}

function readPolicy(configPath = DEFAULT_CONFIG_PATH) {
  return normalizePolicy(readConfigRaw(configPath));
}

function validatePatch(patch) {
  if (!patch || typeof patch !== 'object' || Array.isArray(patch)) {
    throw new Error('配置补丁必须是 JSON 对象。');
  }
  const clean = {};
  for (const [key, val] of Object.entries(patch)) {
    if (key === 'desktopRescueEnabled' || key === 'orcaEnabled' ||
        key === 'orcaRescueEnabled' || key === 'judgeEnabled' || key === 'dryRun') {
      if (typeof val !== 'boolean') throw new Error(key + ' 必须是布尔值。');
      clean[key] = val;
    } else if (key === 'maxConsecutive') {
      if (!Number.isInteger(val) || val < 1 || val > 20) {
        throw new Error('连续救援上限必须是 1 到 20 之间的整数。');
      }
      clean[key] = val;
    } else if (key === 'maxSendsPerWindow') {
      if (!Number.isInteger(val) || val < 1 || val > 100) {
        throw new Error('每小时救援上限必须是 1 到 100 之间的整数。');
      }
      clean[key] = val;
    } else {
      throw new Error('不支持通过界面修改的配置项：' + key);
    }
  }
  return clean;
}

function updatePolicy(patch, configPath = DEFAULT_CONFIG_PATH) {
  const clean = validatePatch(patch);
  const current = readConfigRaw(configPath);
  const next = Object.assign({}, current, clean);
  const serialized = JSON.stringify(next, null, 2) + '\n';
  const tmp = configPath + '.tmp-' + process.pid + '-' + Date.now();
  fs.writeFileSync(tmp, serialized, { encoding: 'utf8' });
  fs.renameSync(tmp, configPath);
  return normalizePolicy(next);
}

function reloadConfigIfChanged(targetCfg, tracker, configPath = DEFAULT_CONFIG_PATH) {
  try {
    const st = fs.statSync(configPath);
    if (tracker.mtimeMs === st.mtimeMs &&
        tracker.ctimeMs === st.ctimeMs &&
        tracker.size === st.size &&
        tracker.ino === st.ino) return false;
    const parsed = readConfigRaw(configPath);
    if (!parsed || typeof parsed !== 'object') return false;
    Object.assign(targetCfg, parsed);
    tracker.mtimeMs = st.mtimeMs;
    tracker.ctimeMs = st.ctimeMs;
    tracker.size = st.size;
    tracker.ino = st.ino;
    return true;
  } catch (e) {
    return false;
  }
}


module.exports = {
  DEFAULT_CONFIG_PATH,
  DEFAULT_ORCA_CLI,
  normalizePolicy,
  readConfigRaw,
  readPolicy,
  validatePatch,
  updatePolicy,
  reloadConfigIfChanged,
};

if (require.main === module) {
  const args = process.argv.slice(2);
  let configPath = DEFAULT_CONFIG_PATH;
  const pathIdx = args.indexOf('--config');
  if (pathIdx >= 0 && args[pathIdx + 1]) configPath = args[pathIdx + 1];
  try {
    if (args.includes('--get')) {
      process.stdout.write(JSON.stringify(readPolicy(configPath)) + '\n');
    } else {
      const fileIdx = args.indexOf('--set-file');
      const setIdx = args.indexOf('--set');
      let patch;
      if (fileIdx >= 0 && args[fileIdx + 1]) {
        const patchText = fs.readFileSync(args[fileIdx + 1], 'utf8').replace(/^\uFEFF/, '');
        patch = JSON.parse(patchText);
      } else if (setIdx >= 0 && args[setIdx + 1]) {
        patch = JSON.parse(args[setIdx + 1]);
      } else {
        throw new Error('用法：node config-store.js --get | --set <json> | --set-file <path>');
      }
      const updated = updatePolicy(patch, configPath);
      process.stdout.write(JSON.stringify(updated) + '\n');
    }
  } catch (e) {
    process.stderr.write(String(e && e.message || e) + '\n');
    process.exit(1);
  }
}
