// Chạy: node --test extension/tests
// Nạp background.js trong một vm với API chrome giả lập để kiểm tra luồng chặn lượt tải.
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import vm from "node:vm";

const source = readFileSync(new URL("../background.js", import.meta.url), "utf8");

function load({ appAccepts = true, appRunning = true, settings = { enabled: true, minSizeKB: 0 } } = {}) {
  const calls = { fetch: [], cancel: [], erase: [], suggest: 0 };
  const listeners = {};
  const chrome = {
    runtime: { onInstalled: { addListener: () => {} } },
    contextMenus: { create: () => {}, onClicked: { addListener: () => {} } },
    storage: { local: { get: async (defaults) => ({ ...defaults, ...settings }) } },
    cookies: { getAll: async () => [{ name: "sid", value: "abc" }] },
    action: { setBadgeBackgroundColor: async () => {}, setBadgeText: async () => {} },
    downloads: {
      onCreated: { addListener: (fn) => (listeners.created = fn) },
      onDeterminingFilename: { addListener: (fn) => (listeners.determining = fn) },
      cancel: async (id) => calls.cancel.push(id),
      erase: async (q) => calls.erase.push(q.id),
    },
  };
  const fetch = async (url, init) => {
    calls.fetch.push({ url, init });
    if (!appRunning) throw new TypeError("Failed to fetch");
    return { ok: appAccepts };
  };
  vm.runInNewContext(source, {
    chrome, fetch, navigator: { userAgent: "TestBrowser/1" }, AbortSignal, setTimeout, console,
  });
  return { calls, listeners };
}

async function fire(listeners, item) {
  let resolveSuggest;
  const suggested = new Promise((r) => (resolveSuggest = r));
  let suggestCount = 0;
  const keepAlive = listeners.determining(item, () => { suggestCount++; resolveSuggest(); });
  // Đợi các thao tác bất đồng bộ trong handler chạy xong.
  await Promise.race([suggested, new Promise((r) => setTimeout(r, 50))]);
  return { keepAlive, suggestCount };
}

const item = {
  id: 7,
  url: "https://files.example.com/abc123/download",
  finalUrl: "https://cdn.example.com/d/abc123?v=token",
  referrer: "https://files.example.com/",
  filename: "big-archive.rar",
  totalBytes: 209007608202,
  state: "in_progress",
  startTime: new Date().toISOString(),
};

test("chặn ở onDeterminingFilename (trước hộp thoại Lưu thành), không dùng onCreated", () => {
  const { listeners } = load();
  assert.equal(typeof listeners.determining, "function");
  assert.equal(listeners.created, undefined);
});

test("app nhận link: hủy lượt tải của trình duyệt, không gọi suggest (không hiện hộp thoại)", async () => {
  const { calls, listeners } = load();
  const { keepAlive, suggestCount } = await fire(listeners, item);

  assert.equal(keepAlive, true);
  assert.equal(suggestCount, 0);
  assert.deepEqual(calls.cancel, [7]);
  assert.deepEqual(calls.erase, [7]);
  const sent = JSON.parse(calls.fetch[0].init.body);
  assert.equal(sent.url, item.finalUrl);
  assert.equal(sent.referer, item.referrer);
  assert.equal(sent.cookies, "sid=abc");
  assert.equal(sent.userAgent, "TestBrowser/1");
  assert.equal(calls.fetch[0].init.headers["X-IdmFake-Client"], "extension");
});

test("app không chạy: để trình duyệt tải bình thường", async () => {
  const { calls, listeners } = load({ appRunning: false });
  const { suggestCount } = await fire(listeners, item);
  assert.equal(suggestCount, 1);
  assert.deepEqual(calls.cancel, []);
});

test("app từ chối (vd. link sai): để trình duyệt tải", async () => {
  const { calls, listeners } = load({ appAccepts: false });
  const { suggestCount } = await fire(listeners, item);
  assert.equal(suggestCount, 1);
  assert.deepEqual(calls.cancel, []);
});

test("tắt tự bắt, link blob:, tệp nhỏ hơn ngưỡng: không gửi sang app", async () => {
  for (const [opts, it] of [
    [{ settings: { enabled: false, minSizeKB: 0 } }, item],
    [{}, { ...item, url: "blob:https://x/1", finalUrl: "blob:https://x/1" }],
    [{ settings: { enabled: true, minSizeKB: 1024 } }, { ...item, totalBytes: 5000 }],
  ]) {
    const { calls, listeners } = load(opts);
    const { suggestCount } = await fire(listeners, it);
    assert.equal(suggestCount, 1);
    assert.equal(calls.fetch.length, 0);
  }
});

test("lịch sử tải mà trình duyệt gọi lại khi khởi động: không gửi sang app, không hủy, không xóa", async () => {
  const hoursAgo = new Date(Date.now() - 3 * 3600_000).toISOString();
  for (const old of [
    { ...item, state: "complete", startTime: hoursAgo },
    { ...item, state: "interrupted", startTime: hoursAgo },
    { ...item, state: "in_progress", startTime: hoursAgo }, // lượt dở từ phiên trước được trình duyệt nạp lại
    { ...item, startTime: undefined },
  ]) {
    const { calls, listeners } = load();
    const { suggestCount } = await fire(listeners, old);
    assert.equal(suggestCount, 1);
    assert.equal(calls.fetch.length, 0);
    assert.deepEqual(calls.cancel, []);
    assert.deepEqual(calls.erase, []);
  }
});
