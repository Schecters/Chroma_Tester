# CLAUDE.md — Chroma 19036 Tester + Chroma Station App

โฟลเดอร์ `D:\Chroma DCR` (ยังไม่อยู่บน GitHub — **ห้ามสร้าง repo / push** จนกว่าผู้ใช้สั่ง)
ภาษา: ข้อความที่ผู้ใช้เห็น / comment / commit = ภาษาไทยได้ · ชื่อ class / method / ตัวแปร = อังกฤษ

## ⚡ กฎความปลอดภัย (สำคัญที่สุด อ่านก่อนแก้ทุกครั้ง)

Chroma 19036 จ่ายไฟได้ **AC 5 kV / DC 6 kV**

- **จ่ายไฟกับเครื่องจริง (192.168.1.194) ได้** — ผู้ใช้อนุญาตแล้ว (27 พ.ย. 2026): START / SAMPLE GET / OPEN GET / SHORT GET / `*TRG`
  ทดสอบ flow จริงกับเครื่องได้ โดย:
  - บอกผู้ใช้ก่อนทุกครั้งว่าจะจ่ายไฟ step / memory ไหน (แรงดันเท่าไร) แล้วค่อยสั่ง
  - เช็ค memory ที่โหลดอยู่ก่อนเริ่ม — ห้ามแก้ / บันทึกทับ memory ผลิต #1–9 โดยไม่ถาม ใช้ memory ทดสอบ (#11 WEB-TEST) เป็นหลัก
  - ใช้ทางเดียวกับผู้ใช้ (token ยืนยัน, MaxRunSeconds, STOP ด่วน) ห้ามข้ามกลไกความปลอดภัยของโปรแกรม
  - ทดสอบ race / stress ที่กด START ซ้ำ ๆ (เช่น `e2e.ps1` ส่วน race) ยังใช้เครื่องจำลอง
  - ผลที่ได้จากเครื่องจริง ให้รายงานตามจริง (PASS / FAIL / ABORT + ค่าวัด)
- **STOP ต้องได้คิวก่อนทุกอย่างเสมอ** — งานอ่านยาว ๆ ต้องขัดจังหวะได้ (`YieldToken` / `CheckYield()`)
  กด STOP ระหว่างที่ START รอคิว → **ห้ามส่ง `SAF:STAR`** (`AbortIfStopped()`)
- งานที่จ่ายไฟจากภายนอก (เว็บ / API) ต้องมี token ยืนยันใช้ครั้งเดียว อายุ 15 วิ
- TCP หลุดระหว่างเทส → ต่อใหม่แล้วส่ง `SAF:STOP` เป็นคำสั่งแรก / ปิดโปรแกรมระหว่างเทส → `SAF:STOP` ก่อนปิด
- ห้ามส่งคำสั่ง RS232-only ทาง LAN: `SYST:KLOC`, `SYST:LOCK:REL`, `SYST:LOCK:REQ`, `RES:AREP`
- โหมด **Auto**: START จาก API / ปุ่ม Manual ต้องถูกปฏิเสธ (409) · แก้ step / memory ไม่ได้ · STOP ได้เสมอ

## 🗂️ โครงสร้าง

```
Chroma19036Tester.sln
src/
  Chroma19036.Core/        ไม่รู้จัก UI — ใช้ร่วมกันทุกโปรเจกต์
    Transport/TcpScpiTransport.cs   TCP + LF, timeout แล้วปิด socket, log ทุก TX/RX
    Protocol/Scpi.cs                parse ตัวเลข (k/m/u/M, %), 9.9E37 = INF, 9.91E37 = OFF
    Protocol/Modes.cs               ชื่อโหมด ↔ node SCPI (YDEL / ICOM / LBAL / ECON)
    Protocol/StepParamMap.cs        parameter ทุกโหมด + ช่วงค่า + SystemParamMap
    Protocol/ResultStateMap.cs      รหัสผล :STAT? → PASS / FAIL / ABORT + ข้อความ
    Protocol/MeterageMap.cs         MET1–8 ของแต่ละโหมด
    Chroma19036Client.cs            Q / W / QSafe / QBatchAsync / ReadStepAsync / WriteParamsAsync /
                                    ReadProgramsAsync / ReadResultsAsync / ReadImpulseWavesAsync ...
    Runtime/TesterEngine.cs         คิวคำสั่ง / STOP ด่วน / ขัดจังหวะงานยาว / reconnect / START-STOP-อ่านผล / token จ่ายไฟ
                                    (ใช้ร่วม Web + Station — log / บันทึกผลผ่าน ITesterHost)
    Runtime/RunSummary.cs           ผล → PASS/FAIL/ABORT/ERROR, รหัส PLC 1–4, step + รหัสแรกที่ FAIL
    Modbus/ModbusTcpClient.cs       Modbus TCP client เขียนเอง (FC01/03/05/06/15/16) timeout = ปิด socket
    Plc/PlcConfig.cs                JSON ค่าตั้ง PLC (ตามด้านล่าง) + Validate()
    Plc/DeltaPlc.cs                 M / D / D32 → coil / register ตาม mCoilBase / dRegBase (IPlcIo)
    Plc/AutoHandshake.cs            state machine โหมด Auto (ไม่มี UI, ทดสอบผ่าน IPlcIo / IAutoTester ได้)
    Plc/OeeCollector.cs             อ่าน OEE ทุก oeePollMs → สรุปรายนาที
    Plc/PlcService.cs               loop เดียวคุย PLC: ต่อใหม่ / handshake / heartbeat / OEE
  Chroma19036.Simulator/   เครื่องจำลอง TCP (SimDevice, FakeChromaServer) + คำสั่งจำลอง SIM:* (ดู Build / Run)
  Chroma19036.Web/         หน้าเว็บทดสอบเดิม port 5174 (TesterService = ตัวห่อ TesterEngine + database / เครื่องจำลอง)
  Chroma19036.Station/     C# WinForms หน้าเครื่อง (Chroma + PLC Delta + HTTPS API) — ดูหัวข้อด้านล่าง
    Services/StationApp.cs          ตัวกลาง: engine + PLC + outbox + โหมด + event
    Services/StationSettings.cs     settings.json + DPAPI · StationDb.cs (SQLite outbox / runs / snapshots)
    Services/OutboxSender.cs        ส่ง ingest / heartbeat + pin cert server · StationLog.cs (ไฟล์รายวัน 90 วัน)
    Api/ApiServer.cs                Kestrel HTTPS /api/v1 + SSE · CertificateStore.cs (self-signed 10 ปี)
    UI/MainForm.cs, UI/SettingsForm.cs
docs/                      คู่มือ / แผน (Chroma19036-Connections.pdf, Chroma-PLC-Dashboard-Plan.pptx, prompts/)
```

- **ใช้ `Chroma19036.Core` เป็น reference — ห้าม copy โค้ดโปรโตคอลไปไว้ในโปรเจกต์ใหม่**
  ถ้าต้องแก้ Core ให้แก้ที่ Core แล้วเช็คว่า `Chroma19036.Web` ยัง build ผ่าน
- Logic คิว / STOP / reconnect อยู่ที่ `Chroma19036.Core/Runtime/TesterEngine.cs` (ย้ายจาก Web แล้ว 27 พ.ย. 2026)
  แก้ที่นี่ที่เดียว — JSON ที่เว็บเดิมส่งยังเหมือนเดิม (ตรวจกับเครื่องจำลองแล้ว)

## 🛠️ Build / Run

- .NET SDK ติดตั้งในเครื่องเป็น 10 → โปรเจกต์ target `net8.0` + `<RollForward>Major</RollForward>`
  (WinForms: `net8.0-windows` + `<UseWindowsForms>true</UseWindowsForms>`)
- `dotnet build Chroma19036Tester.sln`
- เว็บเดิม: `start.bat` (port 5174) — ถ้ากำลังรันอยู่ build จะติด DLL lock → build ไป output อื่นเพื่อเช็ค:
  `dotnet build src/Chroma19036.Web -o <scratch>/buildchk`
- package ที่ใช้อยู่: Microsoft.Data.Sqlite 8.0.11, Microsoft.Extensions.Hosting.WindowsServices 8.0.1
  เพิ่ม package ใหม่ได้เท่าที่จำเป็น และเลือก version ที่ออกมาแล้วอย่างน้อย 2 สัปดาห์ (Modbus เขียนเอง ไม่ใช้ NModbus)
- **Station ใช้ `<RollForward>LatestMajor</RollForward>`** (ไม่ใช่ Major) เพราะใช้ 3 framework (NETCore + WindowsDesktop + AspNetCore):
  เครื่องนี้มี Desktop 8 + 10 แต่ AspNetCore มีแค่ 10 → Major เลือก Desktop 8 + AspNetCore 10 แล้ว **เปิดไม่ขึ้น**
  ("cannot roll-forward to the previously referenced version 10.0.x") · คอมเทสต้องมี **.NET Desktop Runtime + ASP.NET Core Runtime major เดียวกัน (≥ 8)**
- รัน Station: `ChromaStation.exe` (เปิดได้ทีละตัว — Mutex) · ข้อมูลอยู่ `%ProgramData%\ChromaStation\`
  (settings.json, station.db, station.pfx, logs\station-YYYYMMDD.log) · ทดสอบ: ตั้ง env `CHROMA_STATION_DATA=<โฟลเดอร์อื่น>` ไม่ให้ทับค่าจริง
- เครื่องจำลอง (ทั้ง Web และ Station) รับคำสั่งพิเศษทาง TCP ไว้ทดสอบอัตโนมัติ: `SIM:SCEN PassAll|FailStep<n>|Random`, `SIM:STEP:TIME <วิ>`,
  `SIM:DELAY <ms>` (หน่วงต่อบรรทัด เครื่องจริง ~250), `SIM:HANG 1|0`, `SIM:DROP` (ตัดทุก connection) — เครื่องจริงไม่มี ห้ามส่ง
- Station ใช้เครื่องจำลองในตัวได้ (ตั้งค่า "ใช้เครื่องจำลอง", default port **2111** ไม่ชนกับเว็บเดิม 2101)

## 📡 ความรู้เรื่องเครื่อง Chroma 19036 (ทดสอบกับเครื่องจริงแล้ว)

- TCP port **2101**, คำสั่ง / คำตอบจบด้วย LF, บรรทัดไม่เกิน 8192 ตัวอักษร, ต่อได้ทีละ 1 connection อย่างปลอดภัย
- IDN: `Chroma,19036,190360001554,3.04` (FW ≥ 3.00 → ใช้ `SAF:RES:ALL:STAT?` ได้)
- รูปย่อ `SAFety` = **`SAF`** (ไม่ใช่ SAFE) · `TIME:SWITCH` ไม่มีรูปย่อ ต้องพิมพ์เต็ม
- เครื่องตอบ ~**250 ms ต่อ 1 บรรทัด** ไม่ว่ามีกี่ query → รวม query ด้วย `A?;:B?;:C?` (ได้ `a;b;c`) ครั้งละ ~12 ตัว
  (`QBatchAsync`) ถ้าตอบไม่ครบ = มีคำสั่งที่ไม่รองรับ → ถอยไปถามทีละตัว
- ถาม step ที่ไม่มี → **เครื่องเงียบ** (timeout) + error `-114,"Header suffix out of range"` → ต้อง drain `SYST:ERR?` หลัง reconnect
- **บรรทัดที่มีคำสั่งไม่รู้จัก: เครื่องหยุดทั้งบรรทัดที่คำสั่งนั้น** — ตอบเฉพาะ query ก่อนหน้า (k ค่า) + error `-113` → query ลำดับ k คือตัวที่ไม่รองรับ
  `QBatchAsync` ใช้ข้อนี้: ขึ้นต้นทุกบรรทัดด้วย `SAF:STAT?` (ตอบแน่) แล้วจำตัวที่ไม่รองรับทันที (ไม่มี timeout / ต่อใหม่) · เครื่องจำลองทำแบบเดียวกัน
- **FW 3.01** (เครื่อง SN 190360000918, memory #23 9UMA2281) ไม่มี: DCR `TIME:SWITCH`, IWT `DPRAT:LIM:*` `DRA:LIM:*` `DFREQ:LIM:*` (ΔPk% / ΔR.Area / ΔFreq)
  เครื่องจำลองตั้ง `Simulator:Firmware = 3.01` = จำลองข้อนี้ · หน้าเว็บแสดงช่องเหล่านี้ว่า "เครื่องนี้ไม่มีคำสั่งนี้"
- `9.9E37` = INF, `9.91E37` = OFF / ไม่มีค่า · ช่องที่ค่าต่ำสุด > 0 เครื่องจริงตอบ `0` แทน OFF
- รหัสผล `SAF:RES:ALL:STAT?`: 0–6 ทั่วไป (4 ABORT, 5 COMPLETED, 6 PASS) · ≥100 = FAIL = โหมด×100 + สาเหตุ (304 = IR LOW, 502 = DCR HIGH) หลายสาเหตุคั่น `+`
- IWT waveform: Sample `SAF:STEP<n>:IWT:CORR:SAMP:VOLT?` (512 จุด V) · ครั้งล่าสุด `SAF:RES:STEP<n>:IWT:WAV:VOLT?` · SAMPLE GET `SAF:STEP<n>:IWT:CORR:SAMP GET` (จ่ายไฟ)
- memory 1–200: `*RCL n`, `*SAV n`, `MEM:STAT:DEF:NAME? n`, `MEM:STAT:DEF "ชื่อ",n`
- **ไม่มีคำสั่งถามว่าตอนนี้โหลด memory เบอร์ไหน** (คู่มือบทที่ 7 ไม่มี) → Station จำเลขจากการ recall / save ของตัวเอง (settings.memoryNo)
  ถ้าโหลดจากหน้าเครื่อง Station จะไม่รู้ (แสดงเลขเดิม) — จำนวน step อ่านจาก `SAF:SNUM?` ได้จริงเสมอ
- ค่าตั้งเครื่องตอนนี้: AFTER FAIL = STOP, TRIG:SOUR = EXTernal, GFI ON · memory #1–9 = โปรแกรมผลิต 9UMA… · #11 = WEB-TEST (DCR 1 step)
- คู่มือ: `C:\Users\phainphe\Downloads\EN_19036_UserManual_202209 1.pdf` บทที่ 7 (Remote Interface)

## 🏭 Chroma Station App (`src/Chroma19036.Station`) — สเปก

โปรแกรม **C# WinForms** บนคอมเทสหน้าเครื่อง เป็น "เจ้าของเครื่อง" คนเดียว: ต่อ Chroma (TCP 2101) + PLC Delta (Modbus TCP 502)
และเปิด **HTTPS 1 port** (default 8443) ใน WiFi local ให้ Automation Dashboard (server 10.204.206.1) สั่งงาน
หน้าต่างต้องเปิดค้าง — ปิดหน้าต่าง = ถามยืนยัน → `SAF:STOP` → ปิด

### หน้าจอ
- สถานะ: Chroma / PLC / Server (จุดสี + ข้อความ), heartbeat PLC, จำนวน log ค้างส่ง
- โหมด **Manual / Auto** (สลับได้เฉพาะตอนเครื่องว่าง) · memory ที่โหลดอยู่ (เลข + ชื่อ + จำนวน step)
- ผลล่าสุดตัวใหญ่ (PASS / FAIL / ABORT + step ที่ FAIL) · ยอดวันนี้ / กะ
- ปุ่ม **STOP แดงใหญ่** (+ ปุ่ม Esc) กดได้ตลอด · log สด · หน้าตั้งค่า (IP Chroma, PLC, port HTTPS, server URL, API key)
- แสดง **SHA-256 fingerprint ของ certificate** ให้ผู้ดูแลเทียบตอนลงทะเบียนใน Dashboard
- ทำแล้ว (27 พ.ย. 2026): การ์ดสถานะ 4 ใบ (Chroma / PLC / Server / API) มีลิงก์ "⚙ แก้ IP / port" เปิดหน้าตั้งค่าแท็บนั้น · ตั้งค่า = F2
  (แท็บ ทั่วไป / Chroma 19036 / PLC Delta (ตาราง M/D/D32 + address Modbus ที่คำนวณ) / Server-API) · ปุ่มทดสอบการเชื่อมต่อ
  (Chroma: ถ้าเป็นเครื่องที่ต่ออยู่ **ไม่เปิด connection ที่ 2**) · ปุ่ม **START เขียว + ช่อง SN** (Manual เท่านั้น, dialog ยืนยันไฟแรงสูง
  → ออก token แล้วใช้ทันที ผ่าน `StartTestAsync` ทางเดียวกับ API, source = `LOCAL`) · สลับเป็น Auto ต้องยืนยัน
- ทำแล้ว (2 ธ.ค. 2026): **กด START ที่ตัวเครื่อง** → heartbeat เห็น RUNNING ตอนว่าง → `AdoptDeviceRun()` รับเป็นรอบเทส Source = `DEVICE`
  (MonitorAsync เดียวกัน: ค่าสด / MaxRunSeconds / STOP / อ่านผลราย step / บันทึก) · ส่ง server เป็น source `LOCAL` + `startedFrom: "DEVICE"`
  · เทสสั้นกว่า HeartbeatMs อาจไม่ทันเห็น · ปิดได้ด้วย `TesterOptions.TrackDeviceRuns` · หน้าจอมีแท็บ "ผลราย step (รอบล่าสุด)"
  · ตอนต่อเครื่องแล้วเจอ RUNNING ที่โปรแกรมไม่ได้สั่ง ยังส่ง `SAF:STOP` เหมือนเดิม
- query ที่เครื่องไม่รองรับ (`QSafe` / `QBatchAsync`): timeout สั้น `ProbeTimeoutMs` 2 วิ (ไม่ใช้ค่า timeout ที่ผู้ใช้ตั้ง) · ไม่ตอบ + `-113` ครบ 2 ครั้ง
  = จำแล้วข้าม (key แยกตาม IDN, เลข step → `STEP#`) เก็บที่ `chroma-unsupported.txt` · `-114` (step ไม่มี) ไม่นับ · ปุ่มล้างในแท็บ Chroma
  · เครื่องจริง FW 3.04 ไม่มี `IWT:DPRAT / DRA / DFREQ:LIM:PLUS|MIN`

### Modbus TCP — PLC Delta
- ค่าตั้ง (Dashboard ส่งมาทาง `PUT /api/v1/config/plc` แล้วเก็บในเครื่อง):
  ```json
  { "ip": "192.168.1.10", "port": 502, "unitId": 1, "series": "DVP",
    "mCoilBase": 2048, "dRegBase": 4096, "pollMs": 100, "oeePollMs": 1000,
    "signals": {
      "start":   { "type": "M", "addr": 100 }, "stop":      { "type": "M", "addr": 104 },
      "busy":    { "type": "M", "addr": 101 }, "done":      { "type": "M", "addr": 102 },
      "error":   { "type": "M", "addr": 103 }, "result":    { "type": "D", "addr": 200 },
      "failStep":{ "type": "D", "addr": 201 }, "failCode":  { "type": "D", "addr": 202 },
      "memoryNo":{ "type": "D", "addr": 203 }, "heartbeat": { "type": "D", "addr": 210 } },
    "oee": { "run": {"type":"M","addr":300}, "alarm": {"type":"M","addr":301}, "plannedStop": {"type":"M","addr":302},
             "alarmCode": {"type":"D","addr":300}, "total": {"type":"D32","addr":310},
             "ok": {"type":"D32","addr":312}, "ng": {"type":"D32","addr":314}, "idealCtMs": {"type":"D","addr":320} },
    "timeouts": { "startToRunningMs": 3000, "doneAckMs": 10000 } }
  ```
- Delta **DVP**: M0–M1535 = coil `0x0800 + n` (FC01/05/15) · D0–D4095 = holding register `0x1000 + n` (FC03/06/16)
  series อื่น (AS) map ต่างกัน → ใช้ `mCoilBase` / `dRegBase` ที่ตั้งได้ **ห้าม hardcode**
- สัญญาณชนิด `D` = register 16 bit (1 = on) · `D32` = 2 register low word ก่อน (ตรวจกับ PLC จริงอีกครั้ง)
- หลุด → ต่อใหม่ 0.5 / 1 / 2 / 5 วิ · ระหว่าง PLC หลุดในโหมด Auto = ไม่เริ่มเทสใหม่

### Handshake โหมด Auto
1. PLC `start` 0→1 (ขอบขึ้น, poll ทุก `pollMs`) → ตรวจ: โหมด Auto · เครื่องว่าง · ต่อ Chroma ได้ · ไม่มี `done` ค้าง
   ไม่ผ่าน → `error` = 1 + `failCode` = รหัส 90xx (ด้านล่าง) แล้วรอ PLC reset `start`
2. `busy` = 1, `done` = 0, `result` = 0 → ส่ง `SAF:STAR` (ผ่านคิวด่วนเดียวกับ START ปกติ) → `SAF:STAT?` ต้อง RUNNING ภายใน `startToRunningMs`
3. จบ → อ่านผล → เขียน `result` (1 PASS · 2 FAIL · 3 ABORT · 4 ERROR), `failStep` (step แรกที่ FAIL, 0 = ไม่มี),
   `failCode` (รหัสแรกของ step นั้น เช่น 304), `memoryNo`
4. `done` = 1, `busy` = 0 → รอ PLC reset `start` = 0 ภายใน `doneAckMs` (เกิน = error 9005) → `done` = 0
5. PLC `stop` = 1 เมื่อไรก็ได้ → `SAF:STOP` ทันที (ผลรอบนั้น = ABORT)
6. `heartbeat` +1 ทุก 1 วิ (วนที่ 32767 → 0)
- เขียน result / failStep / failCode **ก่อน** set `done` เสมอ
- รหัส error (เขียนที่ `failCode` ตอน `error` = 1): 9001 ไม่ใช่โหมด Auto · 9002 เครื่องไม่ว่าง · 9003 ต่อ Chroma ไม่ได้ ·
  9004 สั่งเริ่มแล้วเครื่องไม่ RUNNING · 9005 PLC ไม่ reset Start · 9006 อ่านผลไม่ได้
- error เคลียร์เมื่อ PLC reset `start` = 0
- พฤติกรรมที่ตกลงตอนทำ (27 พ.ย. 2026):
  - เปิดโปรแกรม = **Manual เสมอ** (ผู้ใช้เลือก) สลับเป็น Auto ทาง `PUT /mode` หรือปุ่มหน้าจอ
  - "เครื่องว่าง" = engine ไม่มีงาน **และ** handshake อยู่ Idle / Rejected (กำลังรอ PLC reset start = ยังไม่ว่าง)
  - start ขึ้นขณะ PLC ยังกด `stop` ค้าง หรือ `done` ยังค้าง → 9002
  - PLC กด stop ระหว่างรอคิว START → ไม่ส่ง `SAF:STAR` และตอบ result 3 ABORT + done ตามปกติ
  - **PLC หลุดระหว่างเทสที่ PLC สั่ง → STOP ทันที** (สัญญาณ stop จาก PLC มาไม่ถึงแล้ว) — ต่อได้แล้วเขียน result 3 + done ให้
  - 9004: นับว่าเริ่มแล้วถ้า poll เห็น RUNNING **หรือ** รอบเทสจบภายใน `startToRunningMs` (step สั้นจบก่อน poll แรก) · เกินเวลา = STOP + error ไม่ส่งผลรอบนั้น
  - 9006 = อ่านผลไม่ได้ → result 4 ERROR + failCode 9006 + error 1 + done 1
  - output ทุกตัวเก็บเป็น shadow: ต่อ PLC ใหม่ = เขียนใหม่ทุกตัว · ลำดับ: ตัวเลข → error → (busy ขึ้นก่อน done ลง / done ขึ้นก่อน busy ลง)
  - PLC ที่รับ TCP แล้วตัดทิ้งทันที: นับว่า "ต่อได้" หลังอ่าน / เขียนรอบแรกสำเร็จ — ไม่งั้นวนต่อถี่ไม่มี backoff (เจอตอนทดสอบ แก้แล้ว)
  - OEE: สถานะแต่ละช่วงนับตามลำดับ plannedStop > alarm > run > stop · counter ลดลง = PLC reset (นับจากค่าใหม่) · PLC หลุด = ช่วงนั้นไม่นับ

### HTTPS API (Dashboard → Station) — **ต้องตรงกับฝั่งเว็บ (`docs/prompts/prompt-dashboard-web.md`)**
- base `https://<ip>:8443/api/v1` · ทุก request ต้องมี `X-Api-Key` (เทียบแบบ constant-time) · ไม่ตรง = 401
- `X-User` (รหัสพนักงาน) / `X-User-Name` = ผู้สั่ง ใช้บันทึกใน log — `X-User-Name` ส่งแบบ **encodeURIComponent** (ชื่อไทย) → ฝั่ง C# ต้อง `Uri.UnescapeDataString`
- ฝั่ง Dashboard (ทำแล้ว, `src/api/lib/chromaStation.js`) pin certificate ด้วย cert ที่เก็บตอนลงทะเบียน + เทียบ SHA-256
  → cert self-signed ของคอมเทสใช้ได้ทั้งแบบ CA:TRUE / CA:FALSE (ทดสอบแล้ว) · fingerprint ที่แสดงบนจอ = SHA-256 ของ cert (hex ตัวใหญ่ ไม่มี ":")
  · ถ้าสร้าง cert ใหม่ ต้องลงทะเบียนใหม่ที่ Dashboard (กด "แก้ไขเครื่อง" → ตรวจเครื่อง)
- certificate self-signed สร้างครั้งแรกแล้วเก็บไว้ (อายุ 10 ปี) · error = JSON `{ "error": "ข้อความไทย" }`
  (400 ค่าผิด · 401 key ผิด · 409 โหมด / สถานะไม่ให้ทำ · 503 ยังไม่ต่อเครื่อง)

| Method | Path | หมายเหตุ |
|---|---|---|
| GET | `/status` | `{ stationId, name, version, mode, state, busy, warning, connected:{chroma,plc,server}, idn, memory:{no,name,steps}, plc:{heartbeat,start,busy,done,error}, lastRun, today:{total,pass,fail}, outboxPending, certSha256 }` |
| GET | `/programs?from=1&count=20` | `[{ index, name, steps }]` |
| POST | `/programs/{n}/recall` | Manual เท่านั้น |
| POST | `/programs/{n}/save` body `{ name }` | Manual · เก็บ snapshot ก่อนบันทึก |
| GET | `/steps` · `/steps/{n}?sub=` | รูปแบบ `StepDefinition` เดียวกับเว็บเดิม (`main, sub, mode, modeLabel, params[{path,label,unit,kind,min,max,percent,tokens,choices,section,note,display,edit,error}]`) |
| PUT | `/steps/{n}?sub=` body `{ "<path>": "<value>" }` | Manual · ส่งเฉพาะที่เปลี่ยน → `{ step, results:[{path,ok,display,error}], warning }` |
| DELETE | `/steps/{n}?sub=` | Manual |
| POST | `/steps` body `{ mode, at? }` | Manual · แทรก step ที่ตำแหน่ง at (ไม่ใส่ = ต่อท้าย) → `{ ok, at, mode, main, total, message, errors[], warnings[] }` |
| PUT | `/steps/{n}/mode` body `{ mode }` | Manual · เปลี่ยนโหมดการเทสของ step หลัก (ค่าตั้งใหม่ทั้ง step) → `{ ok, from, to, message, errors[], step }` |
| GET | `/steps/{n}/waves?sub=` | `{ mode, sample:[512], last:[512]|null }` |
| POST | `/hv/prepare` | `{ token, expiresInSec: 15 }` |
| POST | `/steps/{n}/sample?sub=` body `{ token }` | Manual · จ่ายไฟ |
| POST | `/start` body `{ token, sn }` | Manual · จ่ายไฟ |
| POST | `/stop` | ได้ทุกโหมด ไม่ต้อง token |
| PUT | `/mode` body `{ mode: "Manual"|"Auto" }` | เฉพาะตอนว่าง |
| GET / PUT | `/config/plc` | JSON ด้านบน · PUT ได้เฉพาะ Manual + ว่าง |
| GET | `/events` | SSE: `status`, `live`, `runStarted`, `runCompleted`, `operationDone`, `plc` — รูปแบบ `event: <type>` + `data: <json>` (ping `: ping` ทุก 15 วิ) |

- ทำแล้ว (Station): `/status` มีช่องเพิ่ม `shift, run, live, operation, chroma{target,simulator,lastError}, server{url,lastError}` และ
  `plc` มี `stop, result, failStep, failCode, handshake, lastError, oee` เพิ่ม (ช่องเดิมครบตามตาราง) · `GET /steps` = `{ steps, main, total }` เหมือนเว็บเดิม
- 409 = โหมด Auto / เครื่องไม่ว่าง (`StateConflictException`) · เครื่องไม่ตอบ / หลุด = 503 · body ผิดรูป / path ไม่มี = 400 / 404 เป็น `{ error }`
- `certSha256` (และบนจอ) = hex ตัวใหญ่ไม่มี ":"

### ส่งข้อมูลขึ้น server (Station → Dashboard)
- base ตั้งได้ (default `https://10.204.206.1:5173`) · header `X-Station-Id`, `X-Api-Key` · server cert self-signed → pin fingerprint ที่ตั้งไว้
- `POST /api/chroma/ingest` body `{ "events": [ { "id": "<uuid>", "type": "...", "at": "<ISO8601>", "employeeId": "...", "source": "WEB|PLC|LOCAL", "data": { } } ] }`
  → `{ "accepted": ["<uuid>", ...] }` (server ไม่บันทึกซ้ำถ้า id เดิม)
  - `param_change` `{ memoryNo, memoryName, step, sub, mode, path, label, oldValue, newValue }`
  - `memory_save` `{ memoryNo, name }` · `memory_recall` `{ memoryNo, name }` · `step_delete` `{ memoryNo, step, mode }` · `step_insert` `{ memoryNo, memoryName, at, mode, total }` · `step_mode` `{ memoryNo, memoryName, step, from, to }`
  - `sample_get` `{ memoryNo, step, mode, ok }` · `mode_change` `{ from, to }` · `plc_config` `{ config }`
  - `test_run` `{ startedAt, endedAt, sn, memoryNo, memoryName, result, failStep, failCode, failText, steps:[{ stepNo, mode, outcome, stateCodes, text, mets:[{label,unit,raw}], testTime }] }`
  - `oee_minute` `{ minute, runSec, stopSec, alarmSec, plannedStopSec, totalDelta, okDelta, ngDelta, idealCtMs, alarmCodes:{ "<code>": sec }, testerPass, testerFail }`
    (`idealCtMs` = Ideal cycle time ที่อ่านจาก PLC ในนาทีนั้น ใช้คำนวณ Performance — ไม่มีให้ส่ง null)
  - Dashboard เพิ่มเครื่องแล้วจะได้ **Station ID + API key + Server URL** (`https://10.204.206.1:5173`) — หน้าตั้งค่าของคอมเทสต้องมีช่องให้ใส่ทั้ง 3 ค่า
- `POST /api/chroma/heartbeat` ทุก `HeartbeatMinutes` (ค่าเริ่ม 5 นาที, สุ่ม ±20%) + ทันทีตอนเปิดโปรแกรม / IP เปลี่ยน (`NetworkAddressChanged`) / บันทึกค่าตั้ง
  `{ version, ip, port, name, line, heartbeatSec, mode, state, memory, outboxPending }` — **คอมเทสเป็นผู้กำหนด IP / ชื่อ / Line** server อัปเดตตาม
  `ip` = IP ของการ์ดที่ route ไปหา server (`CertificateStore.RouteIPv4`) ไม่ใช่การ์ดแลนไป Chroma · ไม่ใช้ SN แล้ว (MainForm ไม่มีช่อง SN)
- **Station ID = เลข id จาก Dashboard** (ตอนลงทะเบียนหน้าเว็บแสดง "Station ID = <ตัวเลข>") — ไม่ใช่ชื่อเครื่อง · ว่าง / ไม่ใช่ตัวเลข = ยังไม่ส่งขึ้น server
- **ดึง Server cert SHA-256 อัตโนมัติ** `GET /api/chroma/server-cert/signed?nonce=<hex 32>` + header `X-Station-Id` (**ไม่ส่ง API key**)
  → `{ sha256, validTo, nonce, sig }` · `sig` = HMAC-SHA256(key = API key, ข้อความ `chroma-server-cert|<id>|<nonce>|<sha256>`) hex ตัวเล็ก
  คอมเทสเชื่อเมื่อ sig ถูก **และ** sha256 = cert ที่ได้จาก TLS จริง → บันทึกเป็น ServerCertSha256 (`OutboxSender.TryRefreshServerPinAsync`)
  เรียกเมื่อ: ช่อง SHA-256 ว่าง / ส่งแล้ว cert ไม่ตรง (server เปลี่ยน cert) / ปุ่ม "ดึง SHA-256 จาก server ตอนนี้" — ไม่เกินนาทีละครั้ง
- ทำแล้ว (Station): ช่องเพิ่มที่ไม่กระทบ Dashboard — `test_run` มี `runId` (เลขในเครื่อง), `reason` · `step_delete` / `sample_get` มี `sub`
  · `outcome` ของ step = `Pass|Fail|Aborted|Skip|Incomplete` · `result` = `PASS|FAIL|ABORT|ERROR`
  · วินาทีใน `oee_minute` ปัดเป็นจำนวนเต็ม (Dashboard ใช้ Math.trunc) · `param_change` ส่งเฉพาะที่ค่าเปลี่ยนจริง (เขียนค่าเดิมซ้ำ = ไม่ส่ง)
  · `at` / `startedAt` / `minute` = ISO8601 มี offset (`2026-11-27T12:52:00.000+07:00`)
  · server URL แบบ `http://` ใช้ได้ (ทดสอบ) · `serverCertSha256` = pin (ว่าง = ต้องเป็น cert ที่ Windows เชื่อถือ)
- **Outbox**: ทุก event ลง SQLite ในเครื่องก่อน แล้วส่งเป็นชุด (≤ 100) · ส่งไม่ได้ = ลองใหม่ 5 / 15 / 60 วิ ไม่ทิ้ง · ลบเมื่อได้ `accepted`
- log TX/RX ละเอียด **เก็บในเครื่องเท่านั้น** (ไฟล์รายวัน 90 วัน) ไม่ส่ง server

### ความลับ
- API key / fingerprint เก็บใน `%ProgramData%\ChromaStation\settings.json` โดยเข้ารหัส API key ด้วย DPAPI (`ProtectedData`, LocalMachine)
- **ห้าม** ใส่ key / รหัสผ่านในโค้ดหรือ `appsettings.json` ที่อยู่ในโฟลเดอร์โปรเจกต์

## ✅ ทดสอบก่อนบอกว่าเสร็จ
- build ทั้ง solution ผ่าน, ไม่มี warning ใหม่
- ผู้ใช้สั่ง (27 พ.ย. 2026): **ไม่ต้องสร้างโปรเจกต์ทดสอบใน repo** — ทดสอบด้วยสคริปต์ชั่วคราวนอก repo (PLC จำลอง + fake ingest แบบ Python)
- ทดสอบกับ `Chroma19036.Simulator` + **PLC จำลอง**:
  handshake ครบ (PASS / FAIL / STOP กลางทาง / PLC ไม่ reset Start / Chroma หลุด / PLC หลุด), STOP แซงงานอ่านยาว,
  Auto ปฏิเสธ START จาก API, outbox ส่งซ้ำได้เมื่อ server กลับมา
- รายงานผลตามจริง: ข้อไหนไม่ผ่าน / ข้าม ให้บอกพร้อม output

## แทรก step / เปลี่ยนโหมด (Station + Dashboard)
- เครื่องไม่มีคำสั่ง SCPI แทรก step (มีแต่ปุ่ม [INSERT STEP] หน้าเครื่อง) → `TesterEngine.InsertStepAsync`:
  สร้าง step ใหม่ท้ายสุด (เขียน `CreateProbe` ที่ STEP N+1) → คัดลอกค่า step k → k+1 จากท้ายมาหน้า (`CopyStepAsync` ส่งทีละ 5 คำสั่ง/บรรทัด, บรรทัดมี error ส่งใหม่ทีละคำสั่ง) → เขียน probe โหมดใหม่ที่ตำแหน่ง at
  - เขียนช่องของโหมดอื่นลง step เดิม = เครื่องเปลี่ยนโหมด step นั้น (เครื่องจำลองทำแบบนี้ — **เครื่องจริงยังไม่ยืนยัน** ถ้าไม่เปลี่ยน → หยุดพร้อม error ให้ recall memory เดิม)
  - ไม่คัดลอก CORR:* (Sample waveform / OFFSET) → IWT ที่ถูกเลื่อนต้อง SAMPLE GET ใหม่ (warning) · step ที่มี SUB แทรก / เปลี่ยนโหมดไม่ได้
  - คู่มือ 7-59: `...:IWT:CORR:SAMP <block data>` ตั้ง Sample waveform ได้ (#0 + 512 จุด) — ใช้คัดลอก Sample ตอนเลื่อนได้ในอนาคต
  - ทดสอบ: harness กับ Simulator FW 3.02 / 3.01 ผ่าน (แทรกหน้า / กลาง / ท้าย, ค่า LEV + CHAN ตามไปด้วย, เปลี่ยนโหมด)
- IWT: `CORR:FLUT?` / `CORR:LAPL?` (FW 3.02+) = ค่า Flutter / Laplac ของ Sample (หน้าเครื่องแสดง (xxx) ตอนตั้ง LIMIT+) → แสดงเป็นช่อง ReadOnly
- Flutter (คู่มือ 6): ความยาวรวมของ waveform จาก first-order differential — ตรวจ corona / partial discharge ที่ Area จับไม่ได้ · PULSE = judge.dummy
