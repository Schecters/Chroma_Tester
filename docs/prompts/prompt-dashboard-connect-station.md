# Prompt: เชื่อม Chroma Station (คอมเทส) เข้ากับ Automation Dashboard บน server

> วิธีใช้: เปิด Claude Code บน **server 10.204.206.1** ที่โฟลเดอร์ Automation Dashboard แล้ววางข้อความในกรอบด้านล่าง
> (ฝั่งคอมเทส Chroma Station ทำเสร็จและต่อเครื่อง Chroma จริงได้แล้ว — 27 พ.ย. 2026)

---

```
อ่าน CLAUDE.md ของ repo นี้ก่อน (git pull ก่อนแก้, commit + push หลังแก้, ห้ามไฟล์ลับขึ้น GitHub)
สัญญา API อยู่ที่ D:\Chroma DCR\CLAUDE.md หัวข้อ "Chroma Station App — สเปก" (ถ้าเปิดไม่ได้จาก server ให้ใช้ข้อมูลในข้อความนี้)

สถานะตอนนี้: คอมเทส "Chroma Station" (C# WinForms) รันแล้ว ต่อ Chroma 19036 จริงได้ เปิด HTTPS API ที่ port 8443
และพร้อมส่ง event ขึ้น server ที่ POST /api/chroma/ingest + /api/chroma/heartbeat (มี outbox ในเครื่อง ส่งไม่ได้จะเก็บไว้ส่งใหม่)
ฝั่ง Dashboard มีโค้ด chroma แล้ว (commit 273e4e7 "feat(chroma): หน้า Chroma Tester ...") — งานนี้คือทำให้ใช้งานจริงบน server ได้

1. Deploy
   - git pull บน server ให้ได้ commit chroma · ตรวจว่า service "chroma" (port 5006) รันอยู่ใน api:all
     และ Vite proxy /api/chroma → 5006 ทำงาน (ทั้งโหมด dev และ preview)
   - ตาราง chroma_* ถูกสร้างใน initDatabase() แล้ว (chroma_stations, chroma_events, chroma_param_changes,
     chroma_test_runs, chroma_test_steps, chroma_oee_minutes)
   - ทดสอบ: curl -k -X POST https://127.0.0.1:5173/api/chroma/heartbeat -H "X-Station-Id: 0" -H "X-Api-Key: x" → ต้องได้ 401 JSON (ไม่ใช่ 404)

2. Certificate ของ server ต้อง "คงที่" (สำคัญ)
   - ตอนนี้ vite ใช้ @vitejs/plugin-basic-ssl → cert self-signed อายุแค่ 30 วัน (เช็คแล้ว: notAfter = 12 ธ.ค. 2026)
     หมดแล้ว plugin สร้าง cert ใหม่ → SHA-256 เปลี่ยน → คอมเทสที่ pin fingerprint ไว้จะส่งข้อมูลไม่ได้ (เก็บค้างใน outbox)
   - ให้เปลี่ยนเป็น cert self-signed ของ server เอง อายุ 10 ปี เก็บไฟล์นอก repo (เช่น D:\certs\dashboard.key / .crt
     หรือ path จาก .env) แล้วใช้ server.https / preview.https = { key, cert } — ถ้าไม่มีไฟล์ให้ถอยไปใช้ basicSsl เหมือนเดิม
     · SAN ใส่ IP 10.204.206.1 + ชื่อเครื่อง · ไฟล์ key ห้ามขึ้น GitHub (.gitignore)
   - แจ้ง SHA-256 ของ cert นี้ (hex ตัวใหญ่ไม่มี ":") ให้ผู้ใช้ เพื่อใส่ในคอมเทสช่อง "Server cert SHA-256"
     คำสั่ง: openssl x509 -in dashboard.crt -noout -fingerprint -sha256  (แล้วลบ ":" ออก)
   - ถามผู้ใช้ก่อนเปลี่ยน cert เพราะเบราว์เซอร์ทุกเครื่องจะเตือน cert ใหม่หนึ่งครั้ง

3. Network / Firewall บน server
   - เปิด inbound TCP 5173 ให้คอมเทสส่งเข้ามาได้ (ปกติเปิดอยู่แล้วเพราะเป็นหน้าเว็บ)
   - server ต้องต่อออกไปที่คอมเทส https://<IP คอมเทส>:8443 ได้ (service chroma เรียก /status, /steps, /events ...)

4. ลงทะเบียนเครื่องในหน้า Chroma Tester (ให้ผู้ใช้ทำ / ช่วยตรวจ)
   - IP คอมเทส: 10.204.33.238 (WiFi — DHCP อาจเปลี่ยน ขอ IP คงที่ / DHCP reservation จาก IT ก่อน) · port 8443
   - กด "ตรวจเครื่อง" → fingerprint ต้องตรงกับจอคอมเทส: A5176CA99B0DB8C42D67F378C9B54C9E48395E36C420BC3D2D969EF0246845B4
   - บันทึกแล้วจะได้ stationId (ตัวเลข) + apiKey (แสดงครั้งเดียว) + Server URL → ผู้ใช้เอาไปใส่ที่คอมเทส
     (ตั้งค่า F2 → แท็บ ทั่วไป: Station ID = **ตัวเลข stationId** / แท็บ Server-API: Server URL, Server cert SHA-256, API key)
   - หมายเหตุ: X-Station-Id ที่คอมเทสส่งมา = ค่า Station ID ที่ผู้ใช้กรอก → ต้องเป็นเลข id ของตาราง chroma_stations
     (getStation ใช้ asInt) ถ้ากรอกเป็นชื่อจะได้ 401 — ให้หน้าเว็บตอนลงทะเบียนเสร็จเขียนชัด ๆ ว่า "Station ID = <ตัวเลข>"

5. ตรวจหลังลงทะเบียน
   - ภายใน 30 วิ ต้องมี heartbeat เข้ามา (last_seen อัปเดต) · หน้า Chroma Tester เห็นเครื่อง online / โหมด Manual
   - กด START ที่คอมเทส 1 ครั้ง → ต้องเห็นแถวใน chroma_test_runs + chroma_test_steps
   - ปิด service chroma ชั่วคราวแล้วเปิดใหม่ → คอมเทสส่ง event ที่ค้างตามมาครบ ไม่ซ้ำ (id เดิมตอบ accepted แต่ไม่บันทึกซ้ำ)

ข้อมูลจากฝั่งคอมเทสที่ควรรู้ (ไม่ต้องแก้โค้ด ถ้าโค้ดเดิมรองรับแล้ว — ตรวจให้แน่ใจ):
- ส่ง event ครั้งละ ≤ 100 · `at` / `startedAt` / `minute` = ISO8601 มี offset (+07:00)
- test_run.result = PASS|FAIL|ABORT|ERROR · steps[].outcome = Pass|Fail|Aborted|Skip|Incomplete · failCode เป็นตัวเลข (เช่น 304)
- ช่องเพิ่ม (ไม่ใช้ก็ได้): test_run.runId, test_run.reason, sample_get.sub, step_delete.sub
- oee_minute วินาทีเป็นจำนวนเต็ม · param_change ส่งเฉพาะค่าที่เปลี่ยนจริง · source = WEB | PLC | LOCAL (LOCAL = กดที่หน้าจอคอมเทส)
- SSE /api/v1/events ส่งแบบ "event: <type>\ndata: <json>" · certSha256 ใน /status = hex ตัวใหญ่ไม่มี ":"
- X-User-Name ให้ส่งแบบ encodeURIComponent (โค้ดเดิมทำแล้ว)

ห้าม: ปิดการตรวจ certificate ทั้งระบบ · เก็บ API key แบบข้อความธรรมดา · เปลี่ยน path / JSON ของสัญญา API โดยไม่ถามก่อน
เสร็จแล้ว: อัปเดต CLAUDE.md ของ repo → git status ตรวจไม่มีไฟล์ลับ (โดยเฉพาะ .key) → commit + push → สรุปให้ผู้ใช้
พร้อม "Server cert SHA-256" และขั้นตอนที่ผู้ใช้ต้องทำต่อที่คอมเทส
```
