# SafeEject — External HDD Safe Eject Utility for Windows

โปรแกรมช่วยถอด **External HDD / USB Drive** บน Windows อย่างปลอดภัย แก้ปัญหา Windows แจ้งว่าอุปกรณ์กำลังถูกใช้งานอยู่ทั้งที่ปิดโปรแกรมที่เห็นบนหน้าจอหมดแล้ว

## ความสามารถหลัก (Features)
- **รองรับ External HDD หลาย Partition:** จัดกลุ่มทุก Partition ที่อยู่บน Physical Disk ลูกเดียวกัน และสั่ง Eject ทั้งลูกพร้อมกัน (ซ่อนไดรฟ์ OS `C:` อัตโนมัติ)
- **สแกนหาโปรเซสและไฟล์ที่ล็อกอยู่แบบลึก:**
  - อ่าน Kernel Handle Table (`NtQuerySystemInformation`) โดยกรองเฉพาะ `FILE_TYPE_DISK` เพื่อป้องกันอาการค้างจาก Named Pipe
  - ตรวจหน้าต่าง File Explorer ผ่าน COM (`Shell.Application`) และปิดเฉพาะหน้าต่างที่เปิดไดรฟ์นั้นโดยไม่กระทบ Taskbar
  - อ่าน **Windows Kernel-PnP Event ID 225** เพื่อระบุ PID และ Command Line ตัวจริง (เช่น `explorer.exe /factory`, `dllhost.exe` COM Surrogate หรือ `System PID 4`)
- **ปลอดภัยต่อข้อมูล (Safe Eject Pipeline):**
  - แสดงรายชื่อโปรเซสและไฟล์ที่ค้างอยู่ให้ผู้ใช้ยืนยันก่อนปิดทุกครั้ง (ห้ามปิดโปรเซสระบบสำคัญเด็ดขาด)
  - สั่ง `FlushFileBuffers` เพื่อเขียน Write Cache ลงจานดิสก์ก่อนทุกครั้ง แล้วค่อยสั่ง Hardware Eject (`CM_Request_Device_EjectW`) เพื่อให้หัวอ่าน HDD จอดเก็บและหยุดหมุนจริง
  - มีโหมด **Flush Cache + Dismount & Eject** (ต้องกดยืนยัน) สำหรับเคสที่ไม่มีโปรแกรมผู้ใช้ค้างอยู่แล้ว แต่ `System (PID 4)` ยังถือ NTFS Volume Mount ค้างไว้
- **System Tray & Run at Startup:**
  - ฝังตัวใน System Tray อัปเดตรายการไดรฟ์อัตโนมัติเมื่อเสียบ/ถอด USB (`WM_DEVICECHANGE`)
  - รองรับเปิดอัตโนมัติตอนบูต Windows ผ่าน Task Scheduler (`ONLOGON` + `5s Delay` + `HighestAvailable`) ซ่อนลง System Tray ทันทีโดยไม่เด้ง UAC

## โครงสร้างโปรเจกต์
- `SafeEject/` — แอปพลิเคชัน C# (.NET 8 WPF + Win32 Native P/Invoke)
- `installer/SafeEject.iss` — สคริปต์สร้างตัวติดตั้ง Windows Installer (Inno Setup 6)

## วิธี Build จากซอร์สโค้ด
ต้องติดตั้ง [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (หรือใหม่กว่า) บน Windows:

```powershell
# Build & Publish เป็นไฟล์ .exe ตัวเดียว
dotnet publish SafeEject\SafeEject.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

### วิธีสร้างตัวติดตั้ง Windows Installer (Inno Setup 6)
```powershell
iscc installer\SafeEject.iss
```
ไฟล์ตัวติดตั้งจะถูกสร้างที่ `installer\output\SafeEject-Setup-1.0.0.exe`
