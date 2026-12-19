# Coanda Get

Trình quản lý tải xuống cho Windows: chia tệp thành nhiều đoạn tải song song, lưu tiến độ liên tục,
mất mạng thì tự thử lại và tải tiếp đúng từ byte đã dừng, kể cả sau khi tắt app hay mất điện.

## Tính năng

- Tải nhiều kết nối (mặc định 8), tự cắt đôi đoạn còn nhiều byte nhất cho kết nối rảnh.
- Mất mạng / máy chủ ngắt: thử lại không giới hạn, chờ 1, 2, 4... tối đa 30 giây; có mạng lại thì thử ngay.
- Kết nối "treo" 30 giây không có dữ liệu thì tự mở lại.
- Lưu tiến độ mỗi 2 giây (đẩy dữ liệu xuống đĩa trước rồi mới ghi tiến độ). Đóng app hoặc app bị tắt đột ngột: mở lại sẽ tự tải tiếp.
- Link hết hạn (403/410): báo lỗi kèm nút **Cập nhật link** để dán link mới mà không mất phần đã tải. Nếu tệp trên máy chủ đã khác (kích thước/ETag), app báo lỗi thay vì ghép sai dữ liệu.
- Hàng đợi: giới hạn số tệp tải cùng lúc; giới hạn tốc độ tổng.
- Tiện ích Chrome/Edge: tự chuyển lượt tải của trình duyệt sang app, kèm cookie và referer cho link cần đăng nhập.

Máy chủ không hỗ trợ tải theo đoạn (không trả `206 Partial Content`) thì chỉ tải được một luồng,
và rớt mạng giữa chừng buộc phải tải lại từ đầu; app hiện thông báo này trên mục tải.

## Chạy

Cần .NET 9 SDK.

```powershell
dotnet run --project src/IdmFake.App
```

Đóng gói một tệp exe:

```powershell
dotnet publish src/IdmFake.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

Kết quả là `publish/CoandaGet.exe`. Icon (exe, cửa sổ, tiện ích) được vẽ bằng `tools/make-icon.ps1`; sửa hình thì chạy lại script đó.
Font thương hiệu (Young Display, Bebas Neue Pro, Chivo Mono) lấy từ font đã cài trên máy; thiếu font thì app tự dùng Segoe UI / Consolas.

Tên thư mục mã nguồn, dữ liệu và header nội bộ vẫn giữ `IdmFake` để không mất danh sách tải cũ.
Dữ liệu (danh sách tải, cài đặt) nằm ở `%LOCALAPPDATA%\IdmFake`; đổi bằng biến môi trường `IDMFAKE_DATA_DIR`.
Lưu ý: cookie nhận từ trình duyệt được lưu dạng văn bản thường trong thư mục này để tải tiếp sau khi mở lại app.

## Cài tiện ích trình duyệt

1. Mở `chrome://extensions` (Edge: `edge://extensions`), bật **Developer mode**.
2. Bấm **Load unpacked**, chọn thư mục `extension`.
3. Mở app Coanda Get. Biểu tượng tiện ích sẽ báo "Ứng dụng đang chạy".

Khi app không chạy, trình duyệt tải như bình thường. Có thể chuột phải vào link và chọn **Tải bằng Coanda Get**.

App chỉ nghe ở `127.0.0.1:47321` và chỉ nhận yêu cầu có header `X-IdmFake-Client` từ tiện ích;
trang web thông thường không gửi được link vào app.

## Kiểm thử

```powershell
dotnet test
```

```powershell
node --test extension/tests
```

## Cấu trúc

- `src/IdmFake.Core`: lõi tải (engine chia đoạn, thử lại, lưu tiến độ, hàng đợi, cầu nối trình duyệt). Không phụ thuộc giao diện.
- `src/IdmFake.App`: giao diện WPF.
- `tests/IdmFake.Core.Tests`: test với máy chủ HTTP giả lập rớt kết nối, link hết hạn, máy chủ không hỗ trợ Range.
- `extension`: tiện ích Chrome/Edge (Manifest V3).

## Tự cập nhật

App kiểm tra bản phát hành mới nhất trên GitHub 15 giây sau khi mở, rồi mỗi 6 giờ (tắt được trong Cài đặt). Gặp bản mới, app tải về cạnh tệp exe, kiểm tra kích thước và mã SHA-256 mà GitHub cấp, rồi thay exe khi app thoát. Muốn dùng ngay thì bấm "Khởi động lại" trên thanh báo; các lượt đang tải sẽ tự tải tiếp.

Khi phát hành bản mới:

1. Tăng `<Version>` trong `src/IdmFake.App/IdmFake.App.csproj` (semver, chỉ tăng).
2. `dotnet publish src/IdmFake.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish`
3. Tạo bản phát hành với tag `vX.Y.Z` và đính kèm exe đặt tên đúng `CoandaGet-X.Y.Z-win-x64.exe` (khác tên thì app không nhận).

App chỉ tự thay exe khi chạy từ bản phát hành một tệp và thư mục chứa exe ghi được. Đặt trong thư mục cần quyền quản trị (như Program Files) thì app chỉ báo để người dùng tự tải. Tiện ích trình duyệt cài dạng "Load unpacked" không tự cập nhật.

## Giấy phép

MIT. Xem tệp [LICENSE](LICENSE).
