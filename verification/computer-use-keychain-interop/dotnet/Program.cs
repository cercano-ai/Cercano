using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

// Independent direct P/Invoke consumer; no shared shim or credential export.
static class Native
{
    const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const string Sec = "/System/Library/Frameworks/Security.framework/Security";
    static readonly nint cf = NativeLibrary.Load(CF), sec = NativeLibrary.Load(Sec);
    static nint Constant(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(name.StartsWith("kSec", StringComparison.Ordinal) ? sec : cf, name));
    [DllImport(CF)] static extern nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keys, nint values);
    [DllImport(CF)] static extern void CFDictionarySetValue(nint q, nint key, nint value);
    [DllImport(CF)] static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);
    [DllImport(CF)] static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
    [DllImport(CF)] static extern nuint CFGetTypeID(nint value);
    [DllImport(CF)] static extern nuint CFDataGetTypeID();
    [DllImport(CF)] static extern nint CFDataGetLength(nint value);
    [DllImport(CF)] static extern nint CFDataGetBytePtr(nint value);
    [DllImport(CF)] static extern void CFRelease(nint value);
    [DllImport(Sec)] internal static extern int SecKeychainGetUserInteractionAllowed(out byte allowed);
    [DllImport(Sec)] internal static extern int SecKeychainSetUserInteractionAllowed(byte allowed);
    [DllImport(Sec)] static extern int SecItemCopyMatching(nint q, out nint result);
    [DllImport(Sec)] static extern int SecItemAdd(nint q, nint result);
    [DllImport(Sec)] static extern int SecItemDelete(nint q);
    [DllImport(Sec, EntryPoint = "SecItemCopyMatching")] static extern int PresenceOnly(nint q, nint result);
    [DllImport(Sec)] static extern int SecItemUpdate(nint q, nint changes);
    static nint Dict() => Require(CFDictionaryCreateMutable(0, 0, NativeLibrary.GetExport(cf, "kCFTypeDictionaryKeyCallBacks"), NativeLibrary.GetExport(cf, "kCFTypeDictionaryValueCallBacks")));
    static nint Require(nint p) => p != 0 ? p : throw new InvalidOperationException();
    static void Put(nint q, string key, string constant) => CFDictionarySetValue(q, Constant(key), Constant(constant));
    static void Text(nint q, string key, string text)
    {
        nint str = Require(CFStringCreateWithCString(0, text, 0x08000100));
        try { CFDictionarySetValue(q, Constant(key), str); } finally { CFRelease(str); }
    }
    static nint Query(string s, string a)
    {
        nint q = Dict();
        try {
            Put(q, "kSecClass", "kSecClassGenericPassword");
            Text(q, "kSecAttrService", s); Text(q, "kSecAttrAccount", a);
            Put(q, "kSecAttrSynchronizable", "kCFBooleanFalse");
            Put(q, "kSecUseAuthenticationUI", "kSecUseAuthenticationUIFail");
            return q;
        } catch { CFRelease(q); throw; }
    }
    internal static int Presence(string s, string a)
    {
        nint q = Query(s,a);
        try {
            Put(q, "kSecMatchLimit", "kSecMatchLimitOne");
            // No return-data/attributes/ref flags; NULL result, presence only.
            return PresenceOnly(q, 0);
        } finally { CFRelease(q); }
    }
    internal static int Add(string s, string a, byte[] value)
    {
        nint q = Query(s,a), data = 0;
        try {
            data = Require(CFDataCreate(0, value, value.Length));
            CFDictionarySetValue(q, Constant("kSecValueData"), data);
            return SecItemAdd(q, 0);
        } finally { if (data != 0) CFRelease(data); CFRelease(q); }
    }
    internal static int Delete(string s, string a)
    {
        nint q = Query(s,a);
        try { return SecItemDelete(q); } finally { CFRelease(q); }
    }
    internal static bool Read(string s, string a, byte[] expected)
    {
        nint q = Query(s,a), result = 0;
        byte[] actual = new byte[32];
        try {
            Put(q, "kSecMatchLimit", "kSecMatchLimitOne"); Put(q, "kSecReturnData", "kCFBooleanTrue");
            if (!Program.Status("dotnet-read", SecItemCopyMatching(q, out result))) return false;
            if (result == 0 || CFGetTypeID(result) != CFDataGetTypeID() || CFDataGetLength(result) != 32) return false;
            Marshal.Copy(CFDataGetBytePtr(result), actual, 0, 32);
            bool match = CryptographicOperations.FixedTimeEquals(actual, expected);
            Console.WriteLine($"exact-data-match={match}"); return match;
        } finally { CryptographicOperations.ZeroMemory(actual); if (result != 0) CFRelease(result); CFRelease(q); }
    }
    internal static bool Update(string s, string a, byte[] value)
    {
        nint q = Query(s,a), changes = 0, data = 0;
        try {
            changes = Dict(); data = Require(CFDataCreate(0, value, value.Length));
            CFDictionarySetValue(changes, Constant("kSecValueData"), data);
            return Program.Status("dotnet-update", SecItemUpdate(q, changes));
        } finally { if (data != 0) CFRelease(data); if (changes != 0) CFRelease(changes); CFRelease(q); }
    }
}
static class Program
{
    internal static bool Valid(string s, string a) =>
        Regex.IsMatch(s, @"\Acercano\.computeruse-interop\.service\.[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\z") &&
        Regex.IsMatch(a, @"\Acercano\.computeruse-interop\.account\.[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\z");
    static byte[] Value(string s,string a,string phase) => SHA256.HashData(Encoding.UTF8.GetBytes(s+"\n"+a+"\n"+phase));
    internal static bool Status(string phase, int status) { Console.WriteLine($"phase={phase} status={status}"); return status == 0; }
    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--self-test") {
            string s="cercano.computeruse-interop.service.11111111-1111-4111-8111-111111111111", a=s.Replace("service.","account.",StringComparison.Ordinal);
            if (!Valid(s,a) || Valid(s+"\n",a) || Valid("cercano",a) || Valid(s,s) || Value(s,a,"first").SequenceEqual(Value(s,a,"second"))) return 1;
            LifecycleTests.Run();
            Console.WriteLine("dotnet-synthetic=PASS (no native calls)"); return 0;
        }
        if (args.Length != 3 || (args[0] != "--run-approved" && args[0] != "--run-dotnet-approved") || !Valid(args[1],args[2])) return 2;
        if (args[0] == "--run-dotnet-approved") {
            byte[] initial = Value(args[1],args[2],"first"), updated = Value(args[1],args[2],"second");
            bool passed;
            try { passed = Lifecycle.Run(new NativeLifecycle(args[1],args[2]), initial, updated); }
            finally { CryptographicOperations.ZeroMemory(initial); CryptographicOperations.ZeroMemory(updated); }
            Console.WriteLine(passed ? "dotnet-lifecycle=PASS" : "dotnet-lifecycle=BLOCKED/FAIL; retain exact selectors; no retry/ACL workaround");
            return passed ? 0 : 1;
        }
        // Harness starts this worker only after creator reports successful ownership.
        bool ok = false;
        byte[] first=Value(args[1],args[2],"first"), second=Value(args[1],args[2],"second");
        try {
            if (!Status("save-interaction", Native.SecKeychainGetUserInteractionAllowed(out byte previous))) return 1;
            try {
                if (Status("disable-interaction", Native.SecKeychainSetUserInteractionAllowed(0)) &&
                    Status("verify-disabled", Native.SecKeychainGetUserInteractionAllowed(out byte current)) && current == 0)
                    ok = Native.Read(args[1],args[2],first) && Native.Update(args[1],args[2],second) && Native.Read(args[1],args[2],second);
            } finally {
                bool restored=Status("restore-interaction",Native.SecKeychainSetUserInteractionAllowed(previous));
                bool verified=Status("verify-restored",Native.SecKeychainGetUserInteractionAllowed(out byte after)) && after==previous;
                ok = ok && restored && verified;
            }
        } catch { Console.WriteLine("BLOCKED: native/marshaling failure (details suppressed)"); ok=false; }
        finally { CryptographicOperations.ZeroMemory(first); CryptographicOperations.ZeroMemory(second); }
        Console.WriteLine(ok ? "dotnet-result=PASS" : "dotnet-result=BLOCKED/FAIL; no ACL workaround"); return ok ? 0 : 1;
    }
}
