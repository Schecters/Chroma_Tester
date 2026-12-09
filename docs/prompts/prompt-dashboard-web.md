# Prompt: หน้าเว็บ Chroma Tester ใน Automation Dashboard

> วิธีใช้: เปิด Claude Code ที่โฟลเดอร์ Automation Dashboard (`D:\Automation_Dashboard\Automation 1.0.1`) แล้ววางข้อความในกรอบด้านล่าง
> repo นี้มี CLAUDE.md ของตัวเอง (git pull ก่อนแก้, commit + push หลังแก้, ห้ามไฟล์ลับขึ้น GitHub) — Claude ต้องทำตามนั้น
> สัญญา API ฝั่งคอมเทสอยู่ที่ `D:\Chroma DCR\CLAUDE.md` หัวข้อ "HTTPS API" และ "ส่งข้อมูลขึ้น server" — ต้องตรงกัน
>
> หมายเหตุจากฝั่ง Station (ทำแล้ว 27 พ.ย. 2026 — รายละเอียดใน CLAUDE.md บรรทัด "ทำแล้ว (Station)"):
> SSE ส่งแบบ `event: <type>` + `data: <json>` · `certSha256` = hex ตัวใหญ่ไม่มี ":" · `X-User-Name` รับแบบ encodeURIComponent ·
> มีช่องเพิ่ม (ไม่ต้องใช้ก็ได้): `/status` → `shift, run, live, plc.handshake ...` · `test_run` → `runId, reason` · `sample_get` / `step_delete` → `sub` ·
> วินาทีใน `oee_minute` เป็นจำนวนเต็ม · `param_change` ส่งเฉพาะค่าที่เปลี่ยนจริง

---

```
อ่าน CLAUDE.md ของ repo นี้ก่อน แล้วอ่านสัญญา API ของคอมเทสที่ D:\Chroma DCR\CLAUDE.md
(หัวข้อ "Chroma Station App — สเปก" ทั้งหมด) — ฝั่งเว็บต้องเรียก / รับข้อมูลตามนั้นทุกตัว

งาน: เพิ่มเรื่องใหม่ "Chroma Tester" ใน Automation Dashboard
ให้ admin, me ตั้งค่าและสั่งเครื่อง Chroma 19036 ผ่านคอมเทสหน้าเครื่อง (C# Station App, HTTPS port 8443 ใน WiFi local)
และเก็บ log การแก้ parameter + ผลเทส + OEE ใน PostgreSQL

1. Backend — service ใหม่ id "chroma" port 5006 host 127.0.0.1
   - src/api/services/chroma.js (createServiceApp / listenService เหมือน services/mes.js)
   - src/api/routes/chroma.js ทุก path ขึ้นต้น /api/chroma
   - services.json: เพิ่ม service + prefixes ["/api/chroma"] (ก่อน data) · package.json api:all เพิ่ม chroma
   - src/api/server.js (โหมด api:single) import route นี้ด้วย
   - ตารางใน initDatabase() (src/api/lib/db.js, schema automation_lines):
     chroma_stations (id, name, ip, port, line, location, api_key_enc, cert_sha256, plc_config jsonb,
                      last_seen, last_status jsonb, created_by, created_at)
     chroma_events (id uuid PK, station_id, type, at, employee_id, source, data jsonb, received_at)  ← กันบันทึกซ้ำ
     chroma_param_changes (event_id, station_id, at, employee_id, source, memory_no, memory_name, step, sub, mode,
                           path, label, old_value, new_value, kind)
     chroma_test_runs (id, event_id, station_id, started_at, ended_at, source, sn, memory_no, memory_name,
                       result, fail_step, fail_code, fail_text, employee_id)
     chroma_test_steps (run_id, step_no, mode, outcome, state_codes, text, mets jsonb, test_time)
     chroma_oee_minutes (station_id, minute, run_sec, stop_sec, alarm_sec, planned_stop_sec, total_delta, ok_delta,
                         ng_delta, alarm_codes jsonb, tester_pass, tester_fail, PK(station_id, minute))
   - สิทธิ์: authenticateToken + requireRoles('admin','me') ทุก endpoint ที่สั่งเครื่อง / แก้ค่า / ลงทะเบียนเครื่อง
     (role ตรวจจาก DB ตาม middleware เดิม) — ทุกคำสั่งส่ง X-User / X-User-Name ไปที่คอมเทส
   - proxy ไปคอมเทส: /api/chroma/stations/:id/<path> → https://<ip>:<port>/api/v1/<path> พร้อม X-Api-Key
     · ตรวจ certificate ด้วย fingerprint ที่เก็บไว้ (cert_sha256) ไม่ใช่ปิดการตรวจทั้งหมด
     · timeout ชัดเจน, คอมเทสไม่ตอบ = 503 ข้อความไทย
     · POST /stop ต้องผ่านเร็วที่สุด (ไม่รอคิวอื่น)
   - API key ต่อเครื่อง: สร้างตอนลงทะเบียน แสดงให้ผู้ใช้ครั้งเดียวเพื่อใส่ในคอมเทส · เก็บแบบเข้ารหัส (AES-GCM, key คำนวณจาก JWT_SECRET
     แบบเดียวกับ lib/internalKey.js) เพราะต้องใช้ส่งไปคอมเทส
   - ลงทะเบียนเครื่อง: กรอก IP / port → เรียก /status ครั้งแรก → แสดง certSha256 ให้ผู้ใช้เทียบกับจอคอมเทสแล้วกดยืนยันก่อนบันทึก
   - รับจากคอมเทส: POST /api/chroma/ingest และ /api/chroma/heartbeat (X-Station-Id + X-Api-Key, ไม่ใช้ JWT)
     · ตอบ { accepted: [ids] } · id ซ้ำ = ยังตอบ accepted แต่ไม่บันทึกซ้ำ · แตก event ลงตารางตามชนิด
   - realtime: service chroma ถือ SSE /events ของทุกเครื่องที่มีคนเปิดดูอยู่ แล้ว forward ด้วย io.to(`chroma:<id>`).emit(...)
     (เพิ่มใน src/api/lib/realtime.js ให้ client ขอ join ห้อง chroma:<id> ได้หลังตรวจ login) — ไม่มีคนดู = ปิด SSE
   - สรุป: GET /api/chroma/summary?station=&from=&to=&shift= → ยอดเทส / PASS / FAIL / FAIL ตาม step (Pareto) / ตาม memory
     · GET /api/chroma/param-changes, /api/chroma/runs (+ export CSV) · GET /api/chroma/oee?station=&from=&to=
       (A = run/(planned), P = idealCt×total/run, Q = ok/total — เวลาตามแผน / กะ ใช้ 07:40-19:40 / 19:40-07:40 เหมือน MES)

2. Frontend — src/components/chroma/ + แท็บใหม่ใน src/pages/Home.jsx (id "chroma_tester", label "Chroma Tester")
   - roles ของแท็บ: admin, me (ถามฉันก่อนถ้าจะให้ role อื่นเห็นแบบอ่านอย่างเดียว — ห้ามแก้ roles ของแท็บอื่น)
   - รายการเครื่อง (สถานะ online / โหมด / memory) + ลงทะเบียน / แก้ / ลบเครื่อง
   - Memory: อ่านรายชื่อ 1–200 (ทีละ 20) → โหลด / บันทึกทับ (ยืนยัน)
   - Steps: การ์ดต่อ step แก้ค่าได้ (ช่องที่แก้เป็นสีเหลือง, แสดงช่วงค่า / OFF / CONT / KEY, ส่งเฉพาะที่เปลี่ยน, แสดง ✔ / ✖ ราย field)
     — เลียนแบบหน้า Steps ของโปรแกรมเดิม D:\Chroma DCR\src\Chroma19036.Web\wwwroot\steps.html
   - IWT: กราฟ Sample (แดง) vs ครั้งล่าสุด + แถบช่วง begin–end ของ Area / Dif-Area / Flutter / Laplac ที่ขยับตามค่าที่พิมพ์
     + ชี้เมาส์ดูค่า — ดูต้นแบบใน steps.html (drawStepWave) · ปุ่ม SAMPLE GET (dialog ไฟแรงสูง)
   - ทดสอบ: SN, START (dialog ไฟแรงสูง → /hv/prepare → /start), ค่าสด, ผลราย step, ปุ่ม STOP แดงกดได้ตลอด
   - โหมด Manual / Auto: แสดงชัด · Auto = ปุ่ม START / แก้ค่า / บันทึก ถูกปิด
   - PLC & OEE: ฟอร์มตั้ง address (M / D / D32 + เลข, base ของ Delta DVP / AS) ส่งไป PUT /config/plc, แสดงค่าสด, กราฟ OEE รายวัน / กะ
   - ประวัติ: ผลเทส + การแก้ parameter (ใคร / เมื่อไร / ค่าเดิม → ค่าใหม่), Pareto FAIL step, Export CSV
   - ทุกข้อความภาษาไทย, ใช้สไตล์ / component เดิมของ dashboard, dark mode ได้

3. ทดสอบ: ยังไม่มีคอมเทสจริง → ทำ mock station (node script ตอบตามสัญญา API + SSE + ส่ง ingest) ไว้ใน tools/chroma-mock/
   ทดสอบ: ลงทะเบียน, อ่าน / แก้ step, กราฟ IWT, START / STOP, ingest ซ้ำไม่บันทึกซ้ำ, role อื่นถูกปฏิเสธ 403, คอมเทสดับ = 503
   ตรวจ syntax: node --check ไฟล์ API, npx eslint ไฟล์ jsx

4. เสร็จแล้ว: อัปเดต CLAUDE.md ของ repo (ตาราง service 5006, ตารางโฟลเดอร์ chroma/, หัวข้อ Chroma Tester) →
   git status ตรวจไม่มีไฟล์ลับ → commit + push → บอกฉันขั้นตอนบน server
   (git pull, Stop ทั้งหมด → ปิดเปิด launcher ใหม่เพราะแก้ services.json, Restart หน้าเว็บ)

ห้าม: ให้เบราว์เซอร์ต่อคอมเทสตรง (ต้องผ่าน service chroma) · ปิดการตรวจ certificate แบบทั้งระบบ (NODE_TLS_REJECT_UNAUTHORIZED=0)
· เก็บ API key แบบข้อความธรรมดา · แก้ roles ของแท็บอื่นใน Home.jsx
ถ้าสัญญา API ต้องเปลี่ยน ให้ถามฉันก่อน เพราะต้องแก้ฝั่ง C# ให้ตรงกัน
```
