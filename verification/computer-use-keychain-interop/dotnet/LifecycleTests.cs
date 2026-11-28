static class LifecycleTests
{
    sealed class Fake(string fault, byte initial) : ILifecycle
    {
        internal byte UI = initial;
        internal int Sets, Gets, Ops, Adds, Reads, Updates, Deletes, Presences;
        bool exists;
        byte[] data = [];
        public int GetUI(out byte value) {
            Gets++; value = UI;
            if (fault == "save" && Gets == 1) return -1;
            if (fault == "verify" && Gets == 2) value = 1;
            if (fault == "verify-status" && Gets == 2) return -1;
            if (fault == "restore-verify" && Gets == 3) return -1;
            return 0;
        }
        public int SetUI(byte value) {
            Sets++;
            if (fault == "disable" && Sets == 1 || fault == "restore" && Sets == 2) return -1;
            if (fault == "restore-throw" && Sets == 2) throw new InvalidOperationException();
            UI = value; return 0;
        }
        void Touch() { Ops++; Check(UI == 0, "store called with UI enabled"); }
        public int Presence() {
            Touch(); Presences++;
            if (fault == "presence-denied" || fault == "after-denied" && Presences == 2) return -25293;
            if (fault == "after-present" && Presences == 2 || fault == "collision") return 0;
            return exists ? 0 : Lifecycle.Missing;
        }
        public int Add(byte[] value) {
            Touch(); Adds++;
            if (fault == "duplicate") return -25299;
            if (fault == "add-denied") return -25293;
            if (fault == "add-throw") throw new InvalidOperationException();
            exists = true; data = value.ToArray(); return 0;
        }
        public bool Read(byte[] value) {
            Touch(); Reads++;
            if (fault == "read-throw") throw new InvalidOperationException();
            return fault != "read-denied" && exists && data.SequenceEqual(value);
        }
        public bool Update(byte[] value) {
            Touch(); Updates++;
            if (fault == "update-throw") throw new InvalidOperationException();
            if (fault == "update-denied") return false;
            if (fault != "wrong-update") data = value.ToArray();
            return true;
        }
        public int Delete() {
            Touch(); Deletes++;
            if (fault == "delete-throw") throw new InvalidOperationException();
            if (fault == "delete-denied") return -25308;
            exists = false; return fault == "delete-missing" ? Lifecycle.Missing : 0;
        }
    }
    static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    internal static void Run()
    {
        string[] faults = ["", "collision", "presence-denied", "duplicate", "add-denied", "add-throw",
            "read-denied", "read-throw", "update-denied", "update-throw", "wrong-update", "delete-denied",
            "delete-throw", "delete-missing", "after-denied", "after-present", "save", "disable", "verify",
            "verify-status", "restore", "restore-throw", "restore-verify"];
        foreach (byte initial in new byte[] { 0, 1 }) foreach (string fault in faults) {
            var f = new Fake(fault, initial);
            bool ok = Lifecycle.Run(f, [1], [2]);
            Check(ok == (fault == ""), "result: " + fault);
            bool blocked = fault is "save" or "disable" or "verify" or "verify-status";
            bool unowned = blocked || fault is "collision" or "presence-denied" or "duplicate" or "add-denied" or "add-throw";
            Check(f.Deletes == (unowned ? 0 : 1), "ownership: " + fault);
            Check(f.Adds <= 1 && (!blocked || f.Ops == 0), "gating/retry: " + fault);
            Check(!unowned || f.Reads == 0 && f.Updates == 0, "unowned data access: " + fault);
            Check(f.Sets == (fault == "save" ? 0 : 2), "restore attempt: " + fault);
            Check(fault is "restore" or "restore-throw" || f.UI == initial, "restore state: " + fault);
            if (fault is "restore" or "restore-throw") Check(f.Gets == 3, "restore verification omitted");
            if (fault == "") Check(f.Reads == 2 && f.Updates == 1 && f.Presences == 2, "complete lifecycle");
            if (fault == "delete-missing") Check(f.Presences == 2, "missing delete confirmation");
        }
        Console.WriteLine($"dotnet-ownership-failure-tests=PASS cases={faults.Length * 2} (fake only)");
    }
}
