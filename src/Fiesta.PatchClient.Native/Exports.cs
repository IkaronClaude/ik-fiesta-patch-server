using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiesta.PatchClient;

namespace Fiesta.PatchClient.Native;

/// <summary>
/// C-ABI surface over <see cref="PatchClient"/>, exported by NativeAOT so that
/// C/C++/Delphi launchers can drive patching via <c>fiesta_patch.dll</c>.
/// See fiesta_patch.h for the C declarations. No managed exception ever crosses
/// the boundary — failures come back as a negative return code.
/// </summary>
internal static unsafe class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "fiesta_patch_update", CallConvs = new[] { typeof(CallConvCdecl) })]
    public static int Update(byte* baseUrl, byte* clientDir, int mode, void* progressCb, void* user)
    {
        try
        {
            string? url = Marshal.PtrToStringUTF8((nint)baseUrl);
            string? dir = Marshal.PtrToStringUTF8((nint)clientDir);
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(dir))
                return -2;

            // mode: 0 = update, 1 = light repair, 2 = full repair.
            RepairMode repair = mode switch
            {
                1 => RepairMode.Light,
                2 => RepairMode.Full,
                _ => RepairMode.None,
            };

            IProgress<PatchProgress>? progress = progressCb != null
                ? new NativeProgress(
                    (delegate* unmanaged[Cdecl]<byte*, long, long, byte*, void*, void>)progressCb, user)
                : null;

            PatchResult result = new PatchClient()
                .UpdateAsync(new PatchClientOptions { BaseUrl = url, ClientDir = dir, Repair = repair }, progress)
                .GetAwaiter().GetResult();

            return result.Outcome switch
            {
                PatchOutcome.UpToDate => 0,
                PatchOutcome.Updated => result.SelfUpdated ? 2 : 1, // 2 = the host exe was replaced; relaunch it
                _ => -1,
            };
        }
        catch
        {
            return -1;
        }
    }

    private sealed class NativeProgress(
        delegate* unmanaged[Cdecl]<byte*, long, long, byte*, void*, void> cb, void* user)
        : IProgress<PatchProgress>
    {
        // Function pointers can't be generic type args, so stash them as nint.
        private readonly nint _cb = (nint)cb;
        private readonly nint _user = (nint)user;

        public void Report(PatchProgress p)
        {
            nint phase = Marshal.StringToCoTaskMemUTF8(p.Phase);
            nint msg = Marshal.StringToCoTaskMemUTF8(p.Message);
            try
            {
                ((delegate* unmanaged[Cdecl]<byte*, long, long, byte*, void*, void>)_cb)(
                    (byte*)phase, p.Current, p.Total, (byte*)msg, (void*)_user);
            }
            finally
            {
                Marshal.FreeCoTaskMem(phase);
                Marshal.FreeCoTaskMem(msg);
            }
        }
    }
}
