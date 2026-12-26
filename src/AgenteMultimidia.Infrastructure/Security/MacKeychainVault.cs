using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace AgenteMultimidia.Infrastructure.Security;

/// <summary>
/// Guarda segredos no Keychain do macOS pela API SecItem. Não usa o comando <c>security</c>, que exporia o
/// valor na lista de processos.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed partial class MacKeychainVault : ISecretVault
{
    private const string SecurityLib = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8Encoding = 0x08000100;
    private const int Success = 0;
    private const int ItemNotFound = -25300;

    private static readonly nint Security = NativeLibrary.Load(SecurityLib);
    private static readonly nint CoreFoundation = NativeLibrary.Load(CoreFoundationLib);

    private readonly string _service;
    private readonly string? _keychainPath;

    /// <param name="service">Nome do serviço sob o qual os itens aparecem no Acesso às Chaves.</param>
    /// <param name="keychainPath">Arquivo de Keychain alternativo, usado só em testes; o padrão é o Keychain de login.</param>
    public MacKeychainVault(string service = "LyricMind", string? keychainPath = null)
    {
        _service = service;
        _keychainPath = keychainPath;
    }

    public string DisplayName => "Keychain do macOS";

    public string? Read(string key)
    {
        using CfScope scope = new();
        nint query = CreateQuery(scope, key, forAdd: false);
        CFDictionarySetValue(query, Constant("kSecReturnData"), CfConstant("kCFBooleanTrue"));
        CFDictionarySetValue(query, Constant("kSecMatchLimit"), Constant("kSecMatchLimitOne"));

        int status = SecItemCopyMatching(query, out nint data);
        if (status == ItemNotFound)
        {
            return null;
        }

        ThrowIfFailed(status, "ler", key);
        scope.Track(data);
        byte[] bytes = new byte[(int)CFDataGetLength(data)];
        Marshal.Copy(CFDataGetBytePtr(data), bytes, 0, bytes.Length);
        return Encoding.UTF8.GetString(bytes);
    }

    public void Write(string key, string value)
    {
        using CfScope scope = new();
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        nint data = scope.Track(CFDataCreate(0, bytes, bytes.Length));

        nint changes = CreateDictionary(scope);
        CFDictionarySetValue(changes, Constant("kSecValueData"), data);
        int status = SecItemUpdate(CreateQuery(scope, key, forAdd: false), changes);
        if (status == ItemNotFound)
        {
            nint item = CreateQuery(scope, key, forAdd: true);
            CFDictionarySetValue(item, Constant("kSecValueData"), data);
            CFDictionarySetValue(item, Constant("kSecAttrLabel"), CreateString(scope, $"{_service} ({key})"));
            status = SecItemAdd(item, 0);
        }

        ThrowIfFailed(status, "gravar", key);
    }

    public void Delete(string key)
    {
        using CfScope scope = new();
        int status = SecItemDelete(CreateQuery(scope, key, forAdd: false));
        if (status != ItemNotFound)
        {
            ThrowIfFailed(status, "apagar", key);
        }
    }

    private nint CreateQuery(CfScope scope, string key, bool forAdd)
    {
        nint query = CreateDictionary(scope);
        CFDictionarySetValue(query, Constant("kSecClass"), Constant("kSecClassGenericPassword"));
        CFDictionarySetValue(query, Constant("kSecAttrService"), CreateString(scope, _service));
        CFDictionarySetValue(query, Constant("kSecAttrAccount"), CreateString(scope, key));
        if (_keychainPath is null)
        {
            return query;
        }

        ThrowIfFailed(SecKeychainOpen(_keychainPath, out nint keychain), "abrir", _keychainPath);
        scope.Track(keychain);
        if (forAdd)
        {
            CFDictionarySetValue(query, Constant("kSecUseKeychain"), keychain);
        }
        else
        {
            nint list = scope.Track(CFArrayCreate(0, [keychain], 1, NativeLibrary.GetExport(CoreFoundation, "kCFTypeArrayCallBacks")));
            CFDictionarySetValue(query, Constant("kSecMatchSearchList"), list);
        }

        return query;
    }

    private static nint CreateDictionary(CfScope scope) =>
        scope.Track(CFDictionaryCreateMutable(
            0,
            0,
            NativeLibrary.GetExport(CoreFoundation, "kCFTypeDictionaryKeyCallBacks"),
            NativeLibrary.GetExport(CoreFoundation, "kCFTypeDictionaryValueCallBacks")));

    private static nint CreateString(CfScope scope, string value) =>
        scope.Track(CFStringCreateWithCString(0, value, Utf8Encoding));

    private static nint Constant(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(Security, name));

    private static nint CfConstant(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(CoreFoundation, name));

    private static void ThrowIfFailed(int status, string operation, string key)
    {
        if (status != Success)
        {
            throw new SecretVaultException($"O Keychain do macOS não permitiu {operation} {key} (código {status}).");
        }
    }

    /// <summary>
    /// Libera, ao final da operação, os objetos CoreFoundation criados nela.
    /// </summary>
    private sealed class CfScope : IDisposable
    {
        private readonly List<nint> _objects = [];

        public nint Track(nint value)
        {
            if (value != 0)
            {
                _objects.Add(value);
            }

            return value;
        }

        public void Dispose()
        {
            for (int i = _objects.Count - 1; i >= 0; i--)
            {
                CFRelease(_objects[i]);
            }
        }
    }

    [LibraryImport(SecurityLib)]
    private static partial int SecItemCopyMatching(nint query, out nint result);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemAdd(nint attributes, nint result);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemUpdate(nint query, nint attributesToUpdate);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemDelete(nint query);

    [LibraryImport(SecurityLib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SecKeychainOpen(string path, out nint keychain);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keyCallbacks, nint valueCallbacks);

    [LibraryImport(CoreFoundationLib)]
    private static partial void CFDictionarySetValue(nint dictionary, nint key, nint value);

    [LibraryImport(CoreFoundationLib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint allocator, string value, uint encoding);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDataCreate(nint allocator, byte[] bytes, nint length);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDataGetLength(nint data);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDataGetBytePtr(nint data);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFArrayCreate(nint allocator, nint[] values, nint count, nint callbacks);

    [LibraryImport(CoreFoundationLib)]
    private static partial void CFRelease(nint value);
}
