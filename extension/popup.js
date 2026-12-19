const APP_URL = "http://127.0.0.1:47321";

const enabledBox = document.getElementById("enabled");
const minSizeBox = document.getElementById("minSize");
const statusEl = document.getElementById("status");

async function init() {
  const { enabled, minSizeKB } = await chrome.storage.local.get({ enabled: true, minSizeKB: 0 });
  enabledBox.checked = enabled;
  minSizeBox.value = minSizeKB;

  try {
    const res = await fetch(`${APP_URL}/ping`, {
      headers: { "X-IdmFake-Client": "extension" },
      signal: AbortSignal.timeout(1500),
    });
    if (!res.ok) throw new Error(String(res.status));
    statusEl.textContent = "Ứng dụng đang chạy";
    statusEl.className = "status ok";
  } catch {
    statusEl.textContent = "Ứng dụng chưa chạy: lượt tải sẽ do trình duyệt xử lý";
    statusEl.className = "status bad";
  }
}

enabledBox.addEventListener("change", () => chrome.storage.local.set({ enabled: enabledBox.checked }));
minSizeBox.addEventListener("change", () => {
  const value = Math.max(0, parseInt(minSizeBox.value, 10) || 0);
  minSizeBox.value = value;
  chrome.storage.local.set({ minSizeKB: value });
});

init();
