using System;
using System.Linq;

namespace HomeMedia;

static class KpChromeBindings
{
    internal sealed record Binding(string Slot, string Device, long Revision, string Status, long Observed, int MaxHeight, int? SubscriptionDays, bool AutoMode = true);

    internal static void EnsureSchema(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        HomeDb.Exec(connection, @"CREATE TABLE IF NOT EXISTS kp_chrome_binding (
            slot TEXT PRIMARY KEY, device TEXT UNIQUE, revision INTEGER NOT NULL DEFAULT 1,
            status TEXT NOT NULL DEFAULT 'unknown', observed INTEGER NOT NULL DEFAULT 0, subscription_days INTEGER);
            CREATE TABLE IF NOT EXISTS kp_device_quality (
                device TEXT PRIMARY KEY, max_height INTEGER NOT NULL CHECK(max_height IN (0,1080,2160)));
            CREATE TABLE IF NOT EXISTS kp_device_credentials (device TEXT PRIMARY KEY, sealed TEXT NOT NULL)");
        if (!HomeDb.Query(connection, "PRAGMA table_info(kp_chrome_binding)").Any(row => (string)row[1] == "subscription_days"))
            HomeDb.Exec(connection, "ALTER TABLE kp_chrome_binding ADD COLUMN subscription_days INTEGER");
        if (!HomeDb.Query(connection, "PRAGMA table_info(kp_chrome_binding)").Any(row => (string)row[1] == "auto_mode"))
            HomeDb.Exec(connection, "ALTER TABLE kp_chrome_binding ADD COLUMN auto_mode INTEGER NOT NULL DEFAULT 1");
    }

    internal static void Seed(string slot, string device)
        => HomeDb.With(c => HomeDb.Exec(c,
            "INSERT OR IGNORE INTO kp_chrome_binding(slot,device) VALUES(@slot,@device)",
            ("@slot", slot), ("@device", device)));

    internal static Binding Read(string slot)
        => HomeDb.With(c => HomeDb.Query(c,
            @"SELECT b.slot,b.device,b.revision,b.status,b.observed,COALESCE(q.max_height,0),b.subscription_days,COALESCE(b.auto_mode,1)
              FROM kp_chrome_binding b LEFT JOIN kp_device_quality q ON q.device=b.device WHERE b.slot=@slot",
            ("@slot", slot)).Select(Row).SingleOrDefault());

    internal static Binding ForDevice(string device)
        => HomeDb.With(c => HomeDb.Query(c,
            @"SELECT b.slot,b.device,b.revision,b.status,b.observed,COALESCE(q.max_height,0),b.subscription_days,COALESCE(b.auto_mode,1)
              FROM kp_chrome_binding b LEFT JOIN kp_device_quality q ON q.device=b.device WHERE b.device=@device",
            ("@device", device)).Select(Row).SingleOrDefault());

    internal static bool Move(Binding from, string device)
        => HomeDb.With(c => HomeDb.Exec(c, @"UPDATE kp_chrome_binding
            SET device=@device,revision=revision+1,status='unknown',observed=0,subscription_days=NULL
            WHERE slot=@slot AND revision=@revision
              AND (@device IS NULL OR EXISTS (SELECT 1 FROM devices WHERE id=@device))
              AND NOT EXISTS (SELECT 1 FROM kp_chrome_binding WHERE device=@device AND slot<>@slot)",
            ("@device", device), ("@slot", from.Slot), ("@revision", from.Revision)) == 1);

    internal static bool Observe(Binding binding, string status, int? days = null)
        => HomeDb.With(c => HomeDb.Exec(c, @"UPDATE kp_chrome_binding
            SET status=@status,observed=@now,subscription_days=@days
            WHERE slot=@slot AND device=@device AND revision=@revision",
            ("@status", status), ("@now", HomeDb.Now()), ("@slot", binding.Slot),
            ("@days", status == "active" && days is >= 0 and <= 9999 ? days : (status == "unavailable" ? binding.SubscriptionDays : null)),
            ("@device", binding.Device), ("@revision", binding.Revision)) == 1);

    internal static bool SetQuality(Binding binding, int maxHeight)
    {
        bool ok = HomeDb.With(c => HomeDb.Exec(c, @"INSERT INTO kp_device_quality(device,max_height)
            SELECT device,@height FROM kp_chrome_binding WHERE slot=@slot AND device=@device AND revision=@revision
            ON CONFLICT(device) DO UPDATE SET max_height=excluded.max_height",
            ("@height", maxHeight), ("@slot", binding.Slot), ("@device", binding.Device), ("@revision", binding.Revision)) == 1);
        if (ok && !string.IsNullOrEmpty(binding.Device))
            try { DeviceStore.SetQualitySync(binding.Device, maxHeight); } catch { }
        return ok;
    }

    internal static bool SetAutoMode(Binding binding, bool autoMode)
        => HomeDb.With(c => HomeDb.Exec(c, @"UPDATE kp_chrome_binding
            SET auto_mode=@auto WHERE slot=@slot AND revision=@revision",
            ("@auto", autoMode ? 1 : 0), ("@slot", binding.Slot), ("@revision", binding.Revision)) == 1);

    internal static string ReadCredentials(string device)
        => HomeDb.With(c => HomeDb.Query(c, "SELECT sealed FROM kp_device_credentials WHERE device=@device",
            ("@device", device)).Select(r => (string)r[0]).SingleOrDefault());

    internal static void SaveCredentials(string device, string encrypted)
        => HomeDb.With(c => HomeDb.Exec(c, @"INSERT INTO kp_device_credentials(device,sealed) VALUES(@device,@sealed)
            ON CONFLICT(device) DO UPDATE SET sealed=excluded.sealed", ("@device", device), ("@sealed", encrypted)));

    internal static void ForgetCredentials(string device)
        => HomeDb.With(c => HomeDb.Exec(c, "DELETE FROM kp_device_credentials WHERE device=@device", ("@device", device)));

    static Binding Row(object[] row)
        => new((string)row[0], row[1] as string, Convert.ToInt64(row[2]), (string)row[3], Convert.ToInt64(row[4]),
            Convert.ToInt32(row[5]), row[6] is long days ? checked((int)days) : null,
            row.Length <= 7 || Convert.ToInt64(row[7]) != 0);
}
