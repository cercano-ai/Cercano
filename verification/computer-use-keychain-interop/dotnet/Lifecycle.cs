// Isolated disposable lifecycle. Fakes implement this interface without loading Native.
interface ILifecycle
{
    int GetUI(out byte value);
    int SetUI(byte value);
    int Presence();
    int Add(byte[] value);
    bool Read(byte[] value);
    bool Update(byte[] value);
    int Delete();
}
sealed class NativeLifecycle(string service, string account) : ILifecycle
{
    public int GetUI(out byte value) => Native.SecKeychainGetUserInteractionAllowed(out value);
    public int SetUI(byte value) => Native.SecKeychainSetUserInteractionAllowed(value);
    public int Presence() => Native.Presence(service, account);
    public int Add(byte[] value) => Native.Add(service, account, value);
    public bool Read(byte[] value) => Native.Read(service, account, value);
    public bool Update(byte[] value) => Native.Update(service, account, value);
    public int Delete() => Native.Delete(service, account);
}
static class Lifecycle
{
    internal const int Missing = -25300;
    // Suppress exception details: never emit data or native diagnostic objects.
    static bool Attempt(Func<bool> action)
    {
        try { return action(); }
        catch { Console.WriteLine("BLOCKED: native/marshaling failure (details suppressed)"); return false; }
    }
    internal static bool Run(ILifecycle b, byte[] first, byte[] second)
    {
        bool ok = false, saved = false;
        byte previous = 0;
        try {
            saved = Program.Status("save-interaction", b.GetUI(out previous));
            if (saved && Program.Status("disable-interaction", b.SetUI(0)) &&
                Program.Status("verify-disabled", b.GetUI(out byte current)) && current == 0)
                ok = Owned(b, first, second);
        } catch { Console.WriteLine("BLOCKED: lifecycle exception (details suppressed)"); }
        finally {
            if (saved) {
                bool restored = Attempt(() => Program.Status("restore-interaction", b.SetUI(previous)));
                // Verify even if restoration throws or fails.
                bool verified = Attempt(() => Program.Status("verify-restored", b.GetUI(out byte after)) && after == previous);
                ok = ok && restored && verified;
            }
        }
        return ok;
    }
    static bool Owned(ILifecycle b, byte[] first, byte[] second)
    {
        bool owned = false, ok = false;
        try {
            int before = b.Presence();
            Console.WriteLine($"phase=missing-before status={before}");
            if (before == Missing) {
                int added = b.Add(first);
                owned = added == 0; // No presence result, argv, or failed Add grants cleanup authority.
                if (Program.Status("dotnet-create", added))
                    ok = b.Read(first) && b.Update(second) && b.Read(second);
            }
        } catch { Console.WriteLine("BLOCKED: owned lifecycle exception (details suppressed)"); }
        finally {
            if (owned) {
                bool clean = Attempt(() => {
                    int deleted = b.Delete();
                    Program.Status("dotnet-delete", deleted);
                    if (deleted != 0 && deleted != Missing) return false;
                    int after = b.Presence();
                    Console.WriteLine($"phase=missing-after status={after}");
                    return deleted == 0 && after == Missing;
                });
                if (!clean) Console.WriteLine("RESIDUAL/INDETERMINATE: retain exact selectors; no retry/delete workaround");
                ok = ok && clean;
            }
        }
        return ok;
    }
}
