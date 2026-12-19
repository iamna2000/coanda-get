// Cầu nối tới ứng dụng Coanda Get chạy trên máy (chỉ nghe localhost).
const APP_URL = "http://127.0.0.1:47321";
const MENU_ID = "idmfake-download-link";

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.create({
    id: MENU_ID,
    title: "Tải bằng Coanda Get",
    contexts: ["link", "video", "audio", "image"],
  });
});

async function getSettings() {
  return chrome.storage.local.get({ enabled: true, minSizeKB: 0 });
}

async function cookieHeaderFor(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    return cookies.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch {
    return "";
  }
}

function baseName(path) {
  if (!path) return null;
  const parts = path.split(/[\\/]/);
  return parts[parts.length - 1] || null;
}

async function sendToApp({ url, referer, fileName }) {
  const body = {
    url,
    referer: referer || null,
    cookies: (await cookieHeaderFor(url)) || null,
    userAgent: navigator.userAgent,
    fileName: fileName || null,
  };
  try {
    const res = await fetch(`${APP_URL}/download`, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-IdmFake-Client": "extension" },
      body: JSON.stringify(body),
      signal: AbortSignal.timeout(3000),
    });
    return res.ok;
  } catch {
    return false;
  }
}

async function showFailureBadge() {
  await chrome.action.setBadgeBackgroundColor({ color: "#CF222E" });
  await chrome.action.setBadgeText({ text: "!" });
  setTimeout(() => chrome.action.setBadgeText({ text: "" }), 5000);
}

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId !== MENU_ID) return;
  const url = info.linkUrl || info.srcUrl;
  if (!url || !/^https?:/i.test(url)) return;
  const ok = await sendToApp({ url, referer: info.pageUrl || tab?.url });
  if (!ok) await showFailureBadge();
});

// Lượt tải mới thật sự chỉ vừa bắt đầu vài giây trước. 60 giây chừa cho hộp thoại chậm hoặc máy bận.
const MAX_NEW_DOWNLOAD_AGE_MS = 60_000;

/** Quyết định có chuyển lượt tải sang app không (logic thuần, có test). */
function shouldCapture(item, { enabled, minSizeKB }, now = Date.now()) {
  if (!enabled) return false;
  // Lỗi đã gặp: Brave khi khởi động gọi lại sự kiện này cho cả lịch sử tải (314 mục trong 1 phút),
  // tiện ích gửi hết sang app rồi xóa chúng khỏi lịch sử trình duyệt. Chỉ nhận lượt đang chạy và vừa bắt đầu.
  if (item.state && item.state !== "in_progress") return false;
  const started = Date.parse(item.startTime);
  if (!Number.isFinite(started) || now - started > MAX_NEW_DOWNLOAD_AGE_MS) return false;
  const url = item.finalUrl || item.url;
  // blob:, data: chỉ tồn tại trong trang: app không tải lại được, để trình duyệt tự tải.
  if (!url || !/^https?:/i.test(url)) return false;
  if (minSizeKB > 0 && item.totalBytes > 0 && item.totalBytes < minSizeKB * 1024) return false;
  return true;
}

async function handleDeterminingFilename(item, suggest) {
  let captured = false;
  try {
    if (shouldCapture(item, await getSettings())) {
      captured = await sendToApp({
        url: item.finalUrl || item.url,
        referer: item.referrer,
        fileName: baseName(item.filename),
      });
    }
  } catch {
    captured = false;
  }

  if (!captured) {
    suggest(); // app không chạy hoặc không nhận: trình duyệt tải như bình thường
    return;
  }
  try {
    await chrome.downloads.cancel(item.id);
    await chrome.downloads.erase({ id: item.id });
  } catch {
    // Lượt tải có thể đã kết thúc trước khi kịp hủy.
  }
}

// Chặn ở onDeterminingFilename chứ không ở onCreated: Chrome gọi sự kiện này TRƯỚC khi hiện
// hộp thoại "Lưu thành". Bản cũ dùng onCreated nên người dùng vẫn bị hỏi chỗ lưu dù app đã nhận link.
chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
  handleDeterminingFilename(item, suggest);
  return true; // báo Chrome chờ: suggest() sẽ được gọi bất đồng bộ
});