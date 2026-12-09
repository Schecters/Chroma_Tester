using Chroma19036.Station.Services;
using Chroma19036.Station.UI;

namespace Chroma19036.Station;

static class Program
{
    /// <summary>Chroma Station — โปรแกรมหน้าเครื่อง (เจ้าของเครื่อง Chroma 19036 + PLC Delta + HTTPS API)</summary>
    [STAThread]
    static void Main()
    {
        // เปิดได้ทีละ 1 ตัวต่อเครื่อง (ต่อ Chroma ได้ทีละ connection / port HTTPS เดียว)
        using var single = new Mutex(true, @"Global\ChromaStation19036", out var first);
        if (!first)
        {
            MessageBox.Show("Chroma Station เปิดอยู่แล้ว", "Chroma Station", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();

        StationApp app;
        try
        {
            app = new StationApp(StationSettings.Load());
            // จำ query ที่เครื่องไม่รองรับข้ามการเปิดโปรแกรม (ลบไฟล์ / ปุ่มในหน้าตั้งค่า = ลองถามใหม่ทั้งหมด)
            // ไฟล์รุ่นแรก (unsupported-queries.txt) จำผิดได้ง่าย (error ค้างก็นับ) → ลบทิ้ง
            try { File.Delete(Path.Combine(StationSettings.Folder, "unsupported-queries.txt")); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            Chroma19036.Core.Chroma19036Client.UseUnsupportedStore(Path.Combine(StationSettings.Folder, "chroma-unsupported.txt"));
        }
        catch (Exception e)
        {
            MessageBox.Show("เปิดโปรแกรมไม่ได้:\n" + e.Message, "Chroma Station", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        Application.ThreadException += (_, e) => app.Log.Error("UI: " + e.Exception.Message);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => app.Log.Error("ผิดพลาดร้ายแรง: " + (e.ExceptionObject as Exception)?.Message);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            app.Log.Error("task: " + e.Exception.GetBaseException().Message);
            e.SetObserved();
        };

        Application.Run(new MainForm(app));
    }
}
