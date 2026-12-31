using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenList.Plugin.Hosting;

internal sealed record ProtectedPluginSettings(int SchemaVersion, string Mode, string Payload, string? Nonce = null, string? Tag = null);

/// <summary>Current-user Windows DPAPI, or Unix owner-only AES-GCM master key. Never export plaintext/key in settings records.</summary>
internal sealed class PluginSettingsProtection(PluginHostOptions options)
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private readonly string _keyDirectory = Path.GetFullPath(options.SecretKeyDirectory ?? Path.Combine(options.DataDirectory, ".settings-keys"));
    private static readonly JsonSerializerOptions Json = new() {PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private static byte[] Scope(string scope) => SHA256.HashData(Encoding.UTF8.GetBytes("OpenList.Plugin.Settings/v2:" + scope));

    public string Encrypt(byte[] clear, string scope)
    {
        try
        {
            var aad = Scope(scope);
            if (OperatingSystem.IsWindows())
                return JsonSerializer.Serialize(new ProtectedPluginSettings(2,"dpapi-current-user",Convert.ToBase64String(Dpapi(clear,aad,true))),Json);
            var key=ReadKey(true);
            try
            {
                var nonce=RandomNumberGenerator.GetBytes(12); var tag=new byte[16]; var cipher=new byte[clear.Length];
                using var aes=new AesGcm(key,tag.Length);
                aes.Encrypt(nonce,clear,cipher,tag,aad);
                return JsonSerializer.Serialize(new ProtectedPluginSettings(2,"aes-gcm-owner-key",Convert.ToBase64String(cipher),
                    Convert.ToBase64String(nonce),Convert.ToBase64String(tag)),Json);
            }
            finally {CryptographicOperations.ZeroMemory(key);}
        }
        finally {CryptographicOperations.ZeroMemory(clear);}
    }

    public byte[] Decrypt(string document,string scope)
    {
        var envelope=JsonSerializer.Deserialize<ProtectedPluginSettings>(document,Json) ?? throw new CryptographicException();
        if(envelope.SchemaVersion!=2 || string.IsNullOrEmpty(envelope.Payload)) throw new CryptographicException();
        var payload=Convert.FromBase64String(envelope.Payload);
        var aad=Scope(scope);
        if(envelope.Mode=="dpapi-current-user" && OperatingSystem.IsWindows())
            return Dpapi(payload,aad,false);
        if(envelope.Mode!="aes-gcm-owner-key" || OperatingSystem.IsWindows() || envelope.Nonce is null || envelope.Tag is null)
            throw new CryptographicException();
        var key=ReadKey(false);
        try
        {
            var clear=new byte[payload.Length];
            using var aes=new AesGcm(key,16);
            try {aes.Decrypt(Convert.FromBase64String(envelope.Nonce),payload,Convert.FromBase64String(envelope.Tag),clear,aad); return clear;}
            catch {CryptographicOperations.ZeroMemory(clear);throw;}
        }
        finally {CryptographicOperations.ZeroMemory(key);}
    }

    private byte[] ReadKey(bool create)
    {
        if(OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if(!Directory.Exists(_keyDirectory))
        {
            if(!create) throw new CryptographicException();
            Directory.CreateDirectory(_keyDirectory,PrivateDirectory);
        }
        if((File.GetAttributes(_keyDirectory)&FileAttributes.ReparsePoint)!=0 || File.GetUnixFileMode(_keyDirectory)!=PrivateDirectory)
            throw new CryptographicException();
        var keyFile=Path.Combine(_keyDirectory,"settings-v2.key");
        if(!File.Exists(keyFile))
        {
            if(!create) throw new CryptographicException();
            var key=RandomNumberGenerator.GetBytes(32);
            var temp=Path.Combine(_keyDirectory,"key-"+Guid.NewGuid().ToString("N")+".tmp");
            try
            {
                using(var output=new FileStream(temp,new FileStreamOptions {Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,UnixCreateMode=PrivateFile}))
                { output.Write(key);output.Flush(true);}
                try {File.Move(temp,keyFile,false);}
                catch(IOException) when(File.Exists(keyFile)) { }
            }
            finally {CryptographicOperations.ZeroMemory(key); if(File.Exists(temp)) File.Delete(temp);}
        }
        if((File.GetAttributes(keyFile)&FileAttributes.ReparsePoint)!=0 || File.GetUnixFileMode(keyFile)!=PrivateFile)
            throw new CryptographicException();
        var result=File.ReadAllBytes(keyFile);
        if(result.Length!=32) {CryptographicOperations.ZeroMemory(result);throw new CryptographicException();}
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob data,string? description,ref Blob entropy,IntPtr reserved,IntPtr prompt,uint flags,out Blob output);
    [DllImport("crypt32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob data,IntPtr description,ref Blob entropy,IntPtr reserved,IntPtr prompt,uint flags,out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] Dpapi(byte[] input,byte[] entropy,bool encrypt)
    {
        var dataPin=GCHandle.Alloc(input,GCHandleType.Pinned);
        var entropyPin=GCHandle.Alloc(entropy,GCHandleType.Pinned);
        Blob output=default;
        try
        {
            var data=new Blob {Length=input.Length,Data=dataPin.AddrOfPinnedObject()};
            var extra=new Blob {Length=entropy.Length,Data=entropyPin.AddrOfPinnedObject()};
            // CRYPTPROTECT_UI_FORBIDDEN; no interactive passwords or machine-wide scope.
            var success=encrypt ? CryptProtectData(ref data,null,ref extra,IntPtr.Zero,IntPtr.Zero,1,out output)
                : CryptUnprotectData(ref data,IntPtr.Zero,ref extra,IntPtr.Zero,IntPtr.Zero,1,out output);
            if(!success || output.Length<=0 || output.Length>16*1024*1024 || output.Data==IntPtr.Zero) throw new CryptographicException();
            var result=new byte[output.Length];Marshal.Copy(output.Data,result,0,result.Length);return result;
        }
        finally
        {
            if(output.Data!=IntPtr.Zero)
            {
                if(output.Length>0 && output.Length<=16*1024*1024)
                    Marshal.Copy(new byte[output.Length],0,output.Data,output.Length);
                LocalFree(output.Data);
            }
            entropyPin.Free();dataPin.Free();
        }
    }
}