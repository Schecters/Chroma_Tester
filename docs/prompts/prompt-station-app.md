# Prompt: สร้าง Chroma Station App (C# WinForms)

> วิธีใช้: เปิด Claude Code ที่โฟลเดอร์ `D:\Chroma DCR` แล้ววางข้อความในกรอบด้านล่าง
> (Claude จะอ่าน `D:\Chroma DCR\CLAUDE.md` เองอัตโนมัติ — สเปกเต็มอยู่ในไฟล์นั้น)

---

```
อ่าน CLAUDE.md ให้ครบก่อน โดยเฉพาะ "กฎความปลอดภัย" และหัวข้อ "Chroma Station App — สเปก"
แล้วสร้างโปรเจกต์ใหม่ src/Chroma19036.Station (C# WinForms, net8.0-windows, RollForward Major) ใน Chroma19036Tester.sln

เป้าหมาย: โปรแกรมหน้าเครื่องที่ต่อ Chroma 19036 (TCP 2101) และ PLC Delta (Modbus TCP) แล้วเปิด HTTPS 1 port
ให้ Automation Dashboard สั่งงานได้ — เลือก memory / แก้ parameter / IWT SAMPLE GET + กราฟ / บันทึก memory / สั่งเทส
และโหมด Auto ที่ PLC สั่ง Start แล้วตอบผลกลับเป็น M / D พร้อมส่ง log การแก้ parameter + ผลเทส + ข้อมูล OEE ขึ้น server

ทำเป็นขั้น แต่ละขั้น build ผ่าน + ทดสอบกับเครื่องจำลองก่อนไปขั้นต่อไป และสรุปให้ฉันดูทุกขั้น:

1. แยก logic คิวคำสั่ง / STOP ด่วน / ขัดจังหวะงานยาว / reconnect / START-STOP-อ่านผล ออกจาก
   src/Chroma19036.Web/Services/TesterService.cs ไปไว้ใน Core (เช่น Chroma19036.Core/Runtime/TesterEngine.cs)
   ให้ทั้ง Web เดิมและ Station ใช้ร่วมกัน — เว็บเดิม port 5174 ต้องทำงานเหมือนเดิมทุกอย่าง
2. Modbus TCP client (FC01/03/05/06/15/16) สำหรับ Delta: map M / D ตาม mCoilBase / dRegBase ที่ตั้งได้, D32, reconnect
   + PLC จำลอง (Modbus TCP server เล็ก ๆ) ไว้ใช้ทดสอบ
3. Handshake โหมด Auto ตามสเปกใน CLAUDE.md (Start → Busy → Result / FailStep / FailCode → Done → รอ PLC reset,
   Stop bit, Heartbeat, รหัส error 90xx, timeout) — เขียน state machine แยกคลาส ทดสอบได้โดยไม่ต้องมี UI
4. HTTPS API ในตัว (Kestrel ใน process เดียวกับ WinForms) ตามตารางใน CLAUDE.md ทุก endpoint + SSE /events,
   X-Api-Key, self-signed cert สร้างครั้งแรก + แสดง fingerprint, token ยืนยันจ่ายไฟ, Manual / Auto ปฏิเสธด้วย 409
5. Outbox SQLite + ส่ง /api/chroma/ingest และ /api/chroma/heartbeat (event ตามสเปก, ส่งซ้ำ, ไม่ซ้ำด้วย uuid)
   + เก็บ OEE จาก address ของ PLC ทุก 1 วิ สรุปส่งรายนาที
   ตอนนี้ฝั่ง server ยังไม่มี → ทำ fake ingest server ในโปรเจกต์ทดสอบไว้รับแทน
6. หน้าจอ WinForms: สถานะ Chroma / PLC / Server, โหมด, memory ปัจจุบัน, ผลล่าสุดตัวใหญ่, ยอดวันนี้, ปุ่ม STOP แดงใหญ่ (+Esc),
   log สด, หน้าตั้งค่า (IP Chroma / PLC, port HTTPS, server URL, API key เก็บด้วย DPAPI) — ปิดหน้าต่างต้องยืนยัน + SAF:STOP
7. ทดสอบรวม (สคริปต์อัตโนมัติกับ Simulator + PLC จำลอง + fake ingest แล้วค่อยลองกับเครื่องจริงด้วย memory #11):
   PASS / FAIL ที่ step N / STOP กลางทาง / PLC ไม่ reset Start / Chroma หลุดกลางเทส / PLC หลุด / server ดับแล้วกลับมา /
   Auto ปฏิเสธ START จาก API / STOP แซงงานอ่าน step ยาว (< 0.5 วิ)

ข้อห้าม:
- จ่ายไฟกับเครื่องจริง 192.168.1.194 ได้ ตามเงื่อนไขใน CLAUDE.md (บอกก่อนทุกครั้ง, ใช้ memory ทดสอบ #11, ไม่แก้ memory ผลิต #1–9 โดยไม่ถาม)
  ทดสอบ race / กด START ซ้ำ ๆ ยังใช้เครื่องจำลอง
- ห้าม copy โค้ดโปรโตคอลจาก Core ไปไว้ใน Station — reference Core
- ห้ามใส่ API key / รหัสผ่านในโค้ด / ไฟล์ในโปรเจกต์ · ยังไม่ต้องสร้าง GitHub repo
- สัญญา API (path, JSON, header) ต้องตรงกับ CLAUDE.md เพราะฝั่ง Automation Dashboard ทำตามนี้ — ถ้าต้องเปลี่ยน ให้ถามฉันก่อน
  และแก้ CLAUDE.md กับ docs/prompts/prompt-dashboard-web.md ให้ตรงกัน

ก่อนเริ่มถ้ามีอะไรไม่ชัด (เช่น ไลบรารี Modbus จะเขียนเองหรือใช้ NModbus, port HTTPS) ให้ถามฉันก่อน
จบแต่ละขั้นให้อัปเดต CLAUDE.md ถ้ามีสิ่งที่ค้นพบใหม่ (เช่น พฤติกรรมของ PLC / เครื่อง)
```
