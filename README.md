# StitchInk v2

Ứng dụng ghi chú viết tay, vẽ sơ đồ và chú thích PDF hiệu năng cao cho Windows 10/11 — kết hợp nhân vẽ **Rust Direct2D (`ink_engine.dll`)** với giao diện **WPF (.NET 8)**.

## Tính năng nổi bật
- **Động cơ mực Rust Direct2D native**: Hỗ trợ bút cảm ứng (áp lực, độ nghiêng, palm rejection, đầu tẩy vật lý), 5 ngòi bút (Bút bi, Bút chì, Bút mực/Calligraphy, Highlighter đầu tròn & đầu vát), Laserpoint nháp, 35 công cụ chữ & hình học, và thước kẻ toàn trang.
- **Chú thích PDF sắc nét**: Kết xuất nền PDF siêu nét 3x DPI, tự động chèn thêm trang và xuất PDF vector nguyên bản.
- **Select & Nhận dạng chữ viết tay**: Highlight vùng khoanh Lasso / khung chữ nhật, thanh công cụ chọn trên đỉnh (Cut, Copy, Paste, Clone, Delete, Recognize chữ viết tay qua Windows Ink).
- **Quản lý ghi chú (Browse)**: Tổ chức theo Project → Folder → Note, tìm kiếm trực tiếp, ảnh xem trước trang thật.
- **Tự động cập nhật (Auto-Update)**: Kiểm tra bản phát hành mới trực tiếp từ GitHub Releases (`TheNghiazz/StitchInk`) chỉ cần có kết nối Internet, xác minh mã băm **SHA-256**, tự lưu ghi chú và cập nhật 1-click.

## Build & Chạy kiểm thử cục bộ
Yêu cầu: **.NET 8 SDK**, **Rust stable (`cargo`)**, Windows 10/11 x64.

```powershell
powershell -ExecutionPolicy Bypass -File ".\v2\build-v2.ps1"
```

File chạy phát hành được tạo tại `v2\artifacts\StitchInkV2\StitchInkV2.exe`.

## Phát hành bản mới (Auto-Update sẽ tự động nhận)
### Cách 1 — Phát hành nhanh từ máy local (1 lệnh)
```powershell
powershell -ExecutionPolicy Bypass -File ".\v2\publish-release.ps1" -Version "2.0.1" -Notes "Sửa lỗi và cải tiến hiệu năng"
```
### Cách 2 — Tự động qua GitHub Actions
Cập nhật `<Version>` trong `v2/src/StitchInk.V2.App/StitchInk.V2.App.csproj`, commit và đẩy tag `v*`:
```bash
git tag v2.0.1
git push origin main --tags
```
Workflow `.github/workflows/release.yml` sẽ tự động build, chạy toàn bộ unit test, đóng gói `StitchInkV2-win-x64.zip` + `SHA256SUMS.txt` và phát hành lên **GitHub Releases**.
