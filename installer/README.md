# Bộ cài đặt ALADIN — MSI (cài theo USER, ổ C)

Sinh ra một file **`ALADIN-Setup.msi`** cài add-in vào thư mục người dùng —
**không cần quyền Admin**, không đụng `Program Files`:

```
%AppData%\Autodesk\Revit\Addins\<năm>\ALADIN.addin   <- manifest
%AppData%\Autodesk\Revit\Addins\<năm>\ALADIN\ALADIN.dll   (+ deps/runtimeconfig cho 2025)
```

MSI có **màn hình chọn phiên bản Revit** (feature tree): người cài tick năm muốn cài.
File `.addin` dùng đường dẫn **tương đối** (`ALADIN\ALADIN.dll`) nên không phụ thuộc tên user hay ổ đĩa.

## Cài công cụ WiX (chỉ làm 1 lần)

MSI được dựng bằng WiX v5 (bản MIT miễn phí; **không** dùng v6/v7 vì cần phí OSMF):

```powershell
dotnet tool install --global wix --version 5.0.2
# thêm extension UI cho man hinh chon nam:
$wix = (Get-ChildItem "$env:USERPROFILE\.dotnet\tools\.store\wix" -Recurse -Filter wix.dll | Where-Object FullName -match '\\5\.').FullName
dotnet $wix extension add -g WixToolset.UI.wixext/5.0.2
```

> Lưu ý: trên máy này `wix.exe` bị chính sách chặn chạy trực tiếp, nên các script gọi WiX
> qua `dotnet <wix.dll>`. `Build-Msi.ps1` đã tự xử lý việc này.

## Quy trình

### 1. Build ra ổ D để test
VS Code: `Ctrl+Shift+B` → chọn năm. DLL ra `D:\HTT\TIN_ADDIN\_debug\<năm>\`, Revit nạp trực tiếp để test.

### 2. Khi OK → đóng gói DLL vào bộ cài
```powershell
.\Stage.ps1                 # đóng gói tất cả năm đang có build
.\Stage.ps1 -Years 2025     # chỉ năm 2025
```
Copy file cần thiết từ `_debug\<năm>\` vào `payload\<năm>\`.
(Hoặc copy tay `ALADIN.dll` + với 2025 thêm `ALADIN.deps.json`, `ALADIN.runtimeconfig.json`.)

### 3. Dựng MSI
```powershell
.\Build-Msi.ps1
```
→ tạo `installer\output\ALADIN-Setup.msi`. Script tự phát hiện năm nào có DLL trong
`payload` và chỉ đóng gói các năm đó.

### 4. Cài
Double-click `ALADIN-Setup.msi` → chọn phiên bản Revit → Install.
Khởi động lại Revit để nạp add-in.

## Gỡ cài đặt
- Cách 1: Windows → "Apps" / "Add or remove programs" → tìm **ALADIN Revit Add-in** → Uninstall.
- Cách 2: chạy lại MSI → chọn Remove.
- Cách 3 (dòng lệnh): `msiexec /x ALADIN-Setup.msi`

## Cấu trúc thư mục
```
installer/
├─ Stage.ps1        ← đóng gói DLL từ _debug\<năm> vào payload\<năm>
├─ Build-Msi.ps1    ← dựng ALADIN-Setup.msi từ payload
├─ payload/<năm>/   ← DLL chờ đóng gói (không commit vào git)
├─ wix/
│  ├─ ALADIN.wxs    ← khai báo WiX (per-user, feature theo năm)
│  ├─ ALADIN.addin  ← manifest tĩnh, đường dẫn tương đối
│  └─ license.rtf   ← văn bản license hiển thị khi cài
└─ output/          ← ALADIN-Setup.msi (không commit vào git)
```

## Lưu ý
- Cài per-user → không cần Admin, mỗi user cài riêng.
- Cập nhật: tăng `Version` trong `wix\ALADIN.wxs` rồi dựng lại; MSI tự gỡ bản cũ (MajorUpgrade).
- Revit **không** thay được DLL đang nạp trong cùng phiên → cài/cập nhật xong phải **khởi động lại Revit**.
