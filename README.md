# Chroma 19036 Tester

หน้าเว็บสำหรับทดสอบการควบคุม Chroma 19036 Wound Component EST Analyzer ผ่าน LAN (SCPI, TCP port 2101)
เปิดที่ **http://localhost:5174** หรือ `http://<IP เครื่องนี้>:5174` (ไม่มี login)

## เปิดใช้งาน

- ต้องมี .NET 8 (หรือใหม่กว่า)
- ดับเบิลคลิก `start.bat` หรือ `dotnet run -c Release` ในโฟลเดอร์ `src\Chroma19036.Web`
- หน้า **ตั้งค่า** → ใส่ IP / port ของเครื่อง (ค่าจำไว้ใน database) หรือติ๊ก "ใช้เครื่องจำลอง"

ติดตั้งเป็น Windows Service (เปิดเองตอนเปิดเครื่อง):

```powershell
cd "D:\Chroma DCR"
dotnet publish src\Chroma19036.Web -c Release -o publish
sc.exe create Chroma19036Tester binPath= "\"D:\Chroma DCR\publish\Chroma19036.Web.exe\"" start= auto
sc.exe start Chroma19036Tester
```

firewall: ถ้าจะเปิดจากเครื่องอื่น ต้องเปิด inbound TCP 5174

## หน้าเว็บ

| หน้า | ทำอะไร |
|---|---|
| ทดสอบ | ใส่ SN → START (มี dialog ยืนยัน) → ค่าสด / เวลาที่เหลือ → ผล PASS / FAIL ราย step |
| Steps | อ่าน / แก้ / ลบ step ในเครื่อง (ทุกโหมด), SAMPLE GET ของ IWT, โหลด / บันทึก memory 1-200, สำเนา step ก่อนแก้ |
| ผลการเทส | ประวัติทุกรอบ ค้นตาม SN / วันที่ / ผล, waveform IWT, Export CSV |
| Log | ทุกคำสั่งที่ส่ง (TX) / คำตอบ (RX) / timeout / error แบบสด + ค้นย้อนหลัง + ไฟล์รายวัน `logs\chroma-YYYYMMDD.log` |
| Console | พิมพ์คำสั่ง SCPI เอง (คำสั่งที่จ่ายไฟต้องยืนยัน, คำสั่ง RS232-only ถูกบล็อก) |
| ตั้งค่า | IP / port, เครื่องจำลอง, OPEN / SHORT / SAMPLE correction, ค่า SYSTEM (TEST CONTROL, อุณหภูมิ, L condition, trigger source, function) |

## ความปลอดภัย

- ปุ่ม **STOP** มุมขวาล่าง และปุ่ม **Esc** ใช้ได้ทุกหน้า — ส่ง `SAF:STOP` แซงทุกคำสั่งในคิว
- START / correction / SAMPLE GET / คำสั่ง Console ที่จ่ายไฟ ต้องยืนยันใน dialog ก่อน (token ใช้ครั้งเดียว อายุ 15 วิ)
- คำสั่งทั้งหมดเข้าคิวเดียว ทำทีละคำสั่ง — เปิดหลายแท็บก็ไม่ชนกัน
- TCP หลุดระหว่างเทส → ต่อใหม่อัตโนมัติ แล้วส่ง `SAF:STOP` เป็นคำสั่งแรก / รอบนั้นบันทึกเป็น Aborted
- เกิน `MaxRunSeconds` (appsettings, default 120) → ส่ง STOP เอง
- ⚠ ถ้าต่อเครื่องไม่ได้เลย หน้าเว็บสั่งหยุดไม่ได้ → กด STOP ที่ตัวเครื่อง / ควรต่อ INTERLOCK หลังเครื่องเข้ากับฝาครอบ fixture

## หมายเหตุจากเครื่องจริง (192.168.1.194, FW 3.04)

- รูปย่อของ `SAFety` คือ `SAF` (เช่น `SAF:STAR`, `SAF:STAT?`)
- `TIME:SWITCH` ต้องพิมพ์เต็ม (ไม่มีรูปย่อ)
- ค่า OFF ของ DWELL / TRIGGER DELAY ฯลฯ เครื่องตอบเป็น 0 / ค่า OFF ของ TEST (KEY) และ INF ตอบเป็น 9.91E37 / 9.9E37
- DCR ที่ตั้ง TEST = KEY จะเทสค้างจนกว่าจะกด START / STOP → หน้าเว็บจะ STOP ให้เมื่อเกิน MaxRunSeconds

## โครงสร้าง

```
src/Chroma19036.Core        คุยกับเครื่อง (TCP / SCPI), แปลรหัสผล, ตารางพารามิเตอร์ทุกโหมด
src/Chroma19036.Simulator   เครื่องจำลอง TCP (ใช้ตอนพัฒนา)
src/Chroma19036.Web         ASP.NET Core 8: API + หน้าเว็บ (wwwroot) + SQLite (data/chroma19036.db)
```
