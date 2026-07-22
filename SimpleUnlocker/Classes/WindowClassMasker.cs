using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MinHook;

namespace SU.Classes
{
    /// <summary>
    /// Replaces Win32 window-class names process-wide. Compatible with
    /// .NET Framework 4.6.2 and both 32-bit and 64-bit processes.
    /// </summary>
    internal static class WindowClassMasker
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate ushort RegisterClassWDelegate(IntPtr wndClass);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate ushort RegisterClassExWDelegate(IntPtr wndClassEx);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr CreateWindowExWDelegate(
            uint exStyle, IntPtr className, IntPtr windowName, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu,
            IntPtr instance, IntPtr parameter);

        private sealed class MaskInfo
        {
            internal MaskInfo(string maskedName)
            {
                MaskedName = maskedName;
            }

            internal string MaskedName { get; private set; }
            internal bool Registered { get; set; }
        }

        private static readonly object Sync = new object();
        private static readonly Dictionary<string, MaskInfo> Masks =
            new Dictionary<string, MaskInfo>(StringComparer.Ordinal);
        private static readonly HashSet<string> MaskedNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentQueue<string> Events =
            new ConcurrentQueue<string>();
        private static readonly RandomNumberGenerator SecureRandom =
            RandomNumberGenerator.Create();

        private static HookEngine _engine;
        private static RegisterClassWDelegate _registerClassOriginal;
        private static RegisterClassExWDelegate _registerClassExOriginal;
        private static CreateWindowExWDelegate _createWindowExOriginal;

        internal static void Install()
        {
            if (_engine != null)
                return;

            HookEngine engine = new HookEngine();
            _registerClassOriginal = engine.CreateHook(
                "user32.dll", "RegisterClassW",
                new RegisterClassWDelegate(RegisterClassWDetour));
            _registerClassExOriginal = engine.CreateHook(
                "user32.dll", "RegisterClassExW",
                new RegisterClassExWDelegate(RegisterClassExWDetour));
            _createWindowExOriginal = engine.CreateHook(
                "user32.dll", "CreateWindowExW",
                new CreateWindowExWDelegate(CreateWindowExWDetour));

            engine.EnableHooks();
            _engine = engine;
            Events.Enqueue("Hooks enabled");
        }

        internal static IList<string> GetMappings()
        {
            lock (Sync)
            {
                return Masks
                    .Select(pair => pair.Key + "  ->  " + pair.Value.MaskedName)
                    .ToArray();
            }
        }

        internal static string[] DrainEvents()
        {
            List<string> result = new List<string>();
            string item;
            while (Events.TryDequeue(out item))
                result.Add(item);
            return result.ToArray();
        }

        private static ushort RegisterClassWDetour(IntPtr wndClassPointer)
        {
            try
            {
                NativeMethods.WNDCLASSW wndClass =
                    (NativeMethods.WNDCLASSW)Marshal.PtrToStructure(
                        wndClassPointer, typeof(NativeMethods.WNDCLASSW));
                string originalName = ReadClassName(wndClass.lpszClassName);

                if (originalName == null ||
                    wndClass.hInstance != NativeMethods.GetModuleHandleW(null))
                    return _registerClassOriginal(wndClassPointer);

                lock (Sync)
                {
                    if (MaskedNames.Contains(originalName))
                        return _registerClassOriginal(wndClassPointer);
                }

                MaskInfo info = GetOrCreateMask(originalName);
                lock (Sync)
                {
                    if (info.Registered)
                        return 1;
                }

                using (NativeString maskedName = new NativeString(info.MaskedName))
                {
                    wndClass.lpszClassName = maskedName.Pointer;
                    IntPtr modifiedPointer = Marshal.AllocHGlobal(
                        Marshal.SizeOf(typeof(NativeMethods.WNDCLASSW)));
                    try
                    {
                        Marshal.StructureToPtr(wndClass, modifiedPointer, false);
                        ushort atom = _registerClassOriginal(modifiedPointer);
                        if (atom != 0)
                            MarkRegistered(originalName, info);
                        return atom;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(modifiedPointer);
                    }
                }
            }
            catch (Exception exception)
            {
                Events.Enqueue("RegisterClassW hook error: " + exception.Message);
                return _registerClassOriginal(wndClassPointer);
            }
        }

        private static ushort RegisterClassExWDetour(IntPtr wndClassPointer)
        {
            try
            {
                NativeMethods.WNDCLASSEXW wndClass =
                    (NativeMethods.WNDCLASSEXW)Marshal.PtrToStructure(
                        wndClassPointer, typeof(NativeMethods.WNDCLASSEXW));
                string originalName = ReadClassName(wndClass.lpszClassName);

                if (originalName == null ||
                    wndClass.hInstance != NativeMethods.GetModuleHandleW(null))
                    return _registerClassExOriginal(wndClassPointer);

                lock (Sync)
                {
                    if (MaskedNames.Contains(originalName))
                        return _registerClassExOriginal(wndClassPointer);
                }

                MaskInfo info = GetOrCreateMask(originalName);
                lock (Sync)
                {
                    if (info.Registered)
                        return 1;
                }

                using (NativeString maskedName = new NativeString(info.MaskedName))
                {
                    wndClass.lpszClassName = maskedName.Pointer;
                    IntPtr modifiedPointer = Marshal.AllocHGlobal(
                        Marshal.SizeOf(typeof(NativeMethods.WNDCLASSEXW)));
                    try
                    {
                        Marshal.StructureToPtr(wndClass, modifiedPointer, false);
                        ushort atom = _registerClassExOriginal(modifiedPointer);
                        if (atom != 0)
                            MarkRegistered(originalName, info);
                        return atom;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(modifiedPointer);
                    }
                }
            }
            catch (Exception exception)
            {
                Events.Enqueue("RegisterClassExW hook error: " + exception.Message);
                return _registerClassExOriginal(wndClassPointer);
            }
        }

        private static IntPtr CreateWindowExWDetour(
            uint exStyle, IntPtr className, IntPtr windowName, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu,
            IntPtr instance, IntPtr parameter)
        {
            try
            {
                string originalName = ReadClassName(className);
                if (originalName == null)
                    return CallOriginal(exStyle, className, windowName, style,
                        x, y, width, height, parent, menu, instance, parameter);

                MaskInfo info;
                lock (Sync)
                    Masks.TryGetValue(originalName, out info);

                if (info == null)
                    info = TryCreateSystemAlias(originalName);

                if (info == null || !info.Registered)
                    return CallOriginal(exStyle, className, windowName, style,
                        x, y, width, height, parent, menu, instance, parameter);

                using (NativeString maskedName = new NativeString(info.MaskedName))
                {
                    return CallOriginal(exStyle, maskedName.Pointer, windowName, style,
                        x, y, width, height, parent, menu, instance, parameter);
                }
            }
            catch (Exception exception)
            {
                Events.Enqueue("CreateWindowExW hook error: " + exception.Message);
                return CallOriginal(exStyle, className, windowName, style,
                    x, y, width, height, parent, menu, instance, parameter);
            }
        }

        private static IntPtr CallOriginal(
            uint exStyle, IntPtr className, IntPtr windowName, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu,
            IntPtr instance, IntPtr parameter)
        {
            return _createWindowExOriginal(
                exStyle, className, windowName, style, x, y, width, height,
                parent, menu, instance, parameter);
        }

        private static MaskInfo GetOrCreateMask(string originalName)
        {
            lock (Sync)
            {
                MaskInfo existing;
                if (Masks.TryGetValue(originalName, out existing))
                    return existing;

                string masked = GenerateUniqueName();
                MaskInfo created = new MaskInfo(masked);
                Masks.Add(originalName, created);
                MaskedNames.Add(masked);
                return created;
            }
        }

        private static MaskInfo TryCreateSystemAlias(string originalName)
        {
            lock (Sync)
            {
                MaskInfo existing;
                if (Masks.TryGetValue(originalName, out existing))
                    return existing;
                if (MaskedNames.Contains(originalName))
                    return null;

                NativeMethods.WNDCLASSEXW wndClass =
                    new NativeMethods.WNDCLASSEXW();
                wndClass.cbSize = (uint)Marshal.SizeOf(
                    typeof(NativeMethods.WNDCLASSEXW));

                if (!NativeMethods.GetClassInfoExW(
                    IntPtr.Zero, originalName, ref wndClass))
                    return null;

                MaskInfo info = new MaskInfo(GenerateUniqueName());
                MaskedNames.Add(info.MaskedName);

                using (NativeString maskedName = new NativeString(info.MaskedName))
                {
                    wndClass.hInstance = NativeMethods.GetModuleHandleW(null);
                    wndClass.lpszClassName = maskedName.Pointer;

                    IntPtr pointer = Marshal.AllocHGlobal(
                        Marshal.SizeOf(typeof(NativeMethods.WNDCLASSEXW)));
                    try
                    {
                        Marshal.StructureToPtr(wndClass, pointer, false);
                        info.Registered = _registerClassExOriginal(pointer) != 0;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(pointer);
                    }
                }

                if (!info.Registered)
                {
                    MaskedNames.Remove(info.MaskedName);
                    return null;
                }

                Masks.Add(originalName, info);
                Events.Enqueue("Aliased system class: " + originalName +
                    " -> " + info.MaskedName);
                return info;
            }
        }

        private static void MarkRegistered(string originalName, MaskInfo info)
        {
            lock (Sync)
                info.Registered = true;
            Events.Enqueue("Registered: " + originalName + " -> " + info.MaskedName);
        }

        private static string GenerateUniqueName()
        {
            const int minimumLength = 12;
            const int maximumLength = 32;
            const string firstCharacters =
                "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
            const string remainingCharacters =
                "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

            while (true)
            {
                int length = minimumLength + NextSecureInt(
                    maximumLength - minimumLength + 1);
                char[] name = new char[length];

                name[0] = firstCharacters[NextSecureInt(firstCharacters.Length)];
                for (int index = 1; index < name.Length; index++)
                {
                    name[index] = remainingCharacters[
                        NextSecureInt(remainingCharacters.Length)];
                }

                string result = new string(name);
                if (!MaskedNames.Contains(result))
                    return result;
            }
        }

        /// <summary>
        /// Returns an unbiased cryptographically-random value in
        /// [0, maxExclusive). Rejection sampling avoids the distribution bias
        /// produced by a simple randomByte % maxExclusive expression.
        /// </summary>
        private static int NextSecureInt(int maxExclusive)
        {
            if (maxExclusive <= 0 || maxExclusive > 256)
                throw new ArgumentOutOfRangeException("maxExclusive");

            byte[] randomByte = new byte[1];
            int acceptedLimit = 256 - (256 % maxExclusive);

            do
            {
                SecureRandom.GetBytes(randomByte);
            }
            while (randomByte[0] >= acceptedLimit);

            return randomByte[0] % maxExclusive;
        }

        private static string ReadClassName(IntPtr pointer)
        {
            long value = pointer.ToInt64();
            if (value >= 0 && value <= 0xFFFF)
                return null;
            return Marshal.PtrToStringUni(pointer);
        }

        private sealed class NativeString : IDisposable
        {
            internal NativeString(string value)
            {
                Pointer = Marshal.StringToHGlobalUni(value);
            }

            internal IntPtr Pointer { get; private set; }

            public void Dispose()
            {
                if (Pointer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(Pointer);
                    Pointer = IntPtr.Zero;
                }
            }
        }
    }
}
