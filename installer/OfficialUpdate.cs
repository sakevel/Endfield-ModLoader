using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace ZmlSetup {
    // Only a replacement of the *vendor's* launcher needs Authenticode.
    // A matching receipt remains sufficient for an unchanged, byte-exact copy.
    internal static class Publisher {
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
        struct FileInfo {
            public uint Size;
            [MarshalAs(UnmanagedType.LPWStr)] public string Path;
            public IntPtr Handle,Subject;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Trust {
            public uint Size;
            public IntPtr Policy,Client;
            public uint Ui,Revocation,Choice;
            public IntPtr File;
            public uint Action;
            public IntPtr State,Url;
            public uint Flags,Context;
            public IntPtr Settings;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct ProviderCert { public uint Size; public IntPtr Cert; }
        [DllImport("wintrust.dll",ExactSpelling=true)]
        static extern int WinVerifyTrust(IntPtr window,ref Guid action,ref Trust data);
        [DllImport("wintrust.dll",ExactSpelling=true)]
        static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
        [DllImport("wintrust.dll",ExactSpelling=true)]
        static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr data,uint index,bool countersigner,uint counter);
        [DllImport("wintrust.dll",ExactSpelling=true)]
        static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer,uint index);

        // Authorize the certificate selected by WinVerifyTrust, not a string
        // from the version block or a different embedded signature.
        internal static bool IsLauncher(string path,string expectedHash) {
            if(expectedHash==null)return false;
            using(var handle=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read)) {
                if(handle.Length>128*1024*1024 || Util.HashFile(path)!=expectedHash)return false;
                if(!String.Equals(FileVersionInfo.GetVersionInfo(path).OriginalFilename,"Launcher.exe",
                    StringComparison.OrdinalIgnoreCase))return false;
                var file=new FileInfo {Size=(uint)Marshal.SizeOf(typeof(FileInfo)),Path=path,Handle=handle.SafeFileHandle.DangerousGetHandle()};
                var action=new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // GENERIC_VERIFY_V2
                var data=new Trust {Size=(uint)Marshal.SizeOf(typeof(Trust)),Ui=2,Choice=1,Action=1,Flags=0x1000,
                    File=Marshal.AllocHGlobal(Marshal.SizeOf(file))}; // cache-only, never prompt
                Marshal.StructureToPtr(file,data.File,false);
                try {
                    if(WinVerifyTrust(new IntPtr(-1),ref action,ref data)!=0 || data.State==IntPtr.Zero)return false;
                    var provider=WTHelperProvDataFromStateData(data.State);
                    if(provider==IntPtr.Zero)return false;
                    var signer=WTHelperGetProvSignerFromChain(provider,0,false,0);
                    if(signer==IntPtr.Zero)return false;
                    var ptr=WTHelperGetProvCertFromChain(signer,0);
                    if(ptr==IntPtr.Zero)return false;
                    var cert=(ProviderCert)Marshal.PtrToStructure(ptr,typeof(ProviderCert));
                    if(cert.Cert==IntPtr.Zero)return false;
                    using(var identity=new X509Certificate2(cert.Cert)) {
                        return identity.GetNameInfo(X509NameType.SimpleName,false)=="Shanghai Hypergryph Network Technology Co., Ltd.";
                    }
                } finally {
                    data.Action=2;
                    WinVerifyTrust(new IntPtr(-1),ref action,ref data);
                    Marshal.DestroyStructure(data.File,typeof(FileInfo));
                    Marshal.FreeHGlobal(data.File);
                }
            }
        }
    }

    public static partial class InstallEngine {
        const string Entry="Launcher.exe", Original="Launcher.zml-original.exe", Ini=@"ZML\loader.ini";
        const string Index=@"\res\web\index.html";
        internal static byte[] LoaderConfig(string game,string bridgeHash) {
            if(game.IndexOfAny(new[]{'\r','\n','\0'})>=0)throw new IOException("游戏路径无效。");
            return System.Text.Encoding.Unicode.GetBytes("\uFEFF[loader]\r\ngame="+game+
                "\r\nbridge_sha256="+bridgeHash+"\r\n");
        }
        static bool IsWeb(string path) { return path.IndexOf(@"\res\web\",StringComparison.OrdinalIgnoreCase)>=0; }
        static bool IsPage(string path) { return path.EndsWith(Index,StringComparison.OrdinalIgnoreCase); }
        static bool CleanPage(string html) {
            return html.Length<=128*1024 && html.Contains("qwebchannel.js") && html.Contains("id=\"root\"")
                && html.Contains("</body>") && html.IndexOf("</body>",StringComparison.Ordinal)==html.LastIndexOf("</body>",StringComparison.Ordinal)
                && !html.Contains(Marker) && html.IndexOf("zml-",StringComparison.OrdinalIgnoreCase)<0;
        }
        sealed class UpdatePlan {
            internal readonly Dictionary<string,string> Current=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            internal readonly HashSet<string> Removed=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal byte[] Official;
            internal string Hash;
            internal bool Replaced;
        }
        static byte[] VerifiedBytes(string path,string hash) {
            var bytes=File.ReadAllBytes(path);
            if(hash==null || Util.Hash(bytes)!=hash)throw new IOException("备份或文件在校验期间发生变化："+Path.GetFileName(path));
            return bytes;
        }
        static UpdatePlan Inspect(InstallState state,bool strict=false) {
            if(state.Status!="installed")throw new IOException("没有完成的启动器集成。");
            var plan=new UpdatePlan();
            var entry=state.Files.SingleOrDefault(f=>f.Path==Entry);
            var original=state.Files.SingleOrDefault(f=>f.Path==Original);
            if(entry==null || original==null || entry.Before==null || entry.Before!=original.After || original.Before!=null)
                throw new IOException("官方启动器恢复记录不完整，请保留备份。");
            foreach(var f in state.Files) {
                var path=Util.Under(state.Root,f.Path);
                var hash=Util.HashFile(path);
                plan.Current.Add(f.Path,hash);
                if(f.Before!=null && Util.HashFile(Util.Under(state.Root,f.Backup))!=f.Before)
                    throw new IOException("备份校验失败："+f.Path);
                if(hash==f.After)continue;
                if(!strict) {
                    if(f.Path==Entry || f.Path==Original) {
                        if(hash==null || hash==entry.Before || Publisher.IsLauncher(path,hash))continue;
                        throw new IOException("入口已变化，但不能确认是鹰角签名的 Launcher.exe，未覆盖："+f.Path);
                    }
                    if(IsPage(f.Path)) {
                        if(hash==null) {plan.Removed.Add(f.Path);continue;}
                        if(new System.IO.FileInfo(path).Length<=128*1024 && CleanPage(File.ReadAllText(path,Util.Utf8)))continue;
                    }
                    // An updater can replace a whole version directory, including
                    // our injected companions. Never recreate a retired version.
                    if(hash==null && f.Before==null && IsWeb(f.Path))continue;
                }
                throw new IOException("文件已被其他程序更改，未覆盖："+f.Path+"。请备份后处理冲突。");
            }
            var installed=plan.Current[Entry];
            var saved=plan.Current[Original];
            var from=entry.Backup;
            plan.Hash=entry.Before;
            if(installed!=null && installed!=entry.After && installed!=entry.Before) {
                if(saved!=null && saved!=entry.Before && saved!=installed)
                    throw new IOException("发现两个不同的新版官方入口，请先核对更新。");
                plan.Hash=installed;from=Entry;
            } else if(saved!=null && saved!=entry.Before) {
                plan.Hash=saved;from=Original;
            }
            plan.Official=VerifiedBytes(Util.Under(state.Root,from),plan.Hash);
            plan.Replaced=entry.Before!=plan.Hash;
            return plan;
        }
        static byte[] Baseline(InstallState state,OwnedFile f) {
            return f.Before==null?null:VerifiedBytes(Util.Under(state.Root,f.Backup),f.Before);
        }
        static void WriteOrRemove(string path,byte[] value) {
            if(value!=null)Util.Atomic(path,value);
            else if(File.Exists(path))File.Delete(path);
        }
        static string Digest(byte[] value) {return value==null?null:Util.Hash(value);}

        // A single transaction covers the bridge, loader configuration, webpage,
        // baseline rotation and receipt. Snapshot only files we intend to change.
        static void ApplyChanges(InstallState state,UpdatePlan plan,Dictionary<string,byte[]> edits,
                byte[] receipt,int failAfter,Action<int,string> progress=null) {
            var statePath=Util.StatePath(state.Root);
            var batch=@"ZML\backups\u-"+Guid.NewGuid().ToString("N").Substring(0,16)+@"\";
            var undo=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
            var applied=new List<string>();
            if(Util.HashFile(statePath)!=Util.Hash(receipt))throw new IOException("安装状态已变化，请重试。");
            Util.Atomic(Util.Under(state.Root,batch+"launcher-state.json"),receipt);
            foreach(var relative in edits.Keys) {
                var path=Util.Under(state.Root,relative);
                var current=File.Exists(path)?File.ReadAllBytes(path):null;
                string expected;
                if(!plan.Current.TryGetValue(relative,out expected) || Digest(current)!=expected)
                    throw new IOException("文件在操作期间已变化："+relative);
                if(current!=null)Util.Atomic(Util.Under(state.Root,batch+relative),current);
                undo.Add(relative,current);
            }
            try {
                foreach(var pair in edits) {
                    var path=Util.Under(state.Root,pair.Key);
                    if(Util.HashFile(path)!=plan.Current[pair.Key])throw new IOException("文件在写入前改变："+pair.Key);
                    WriteOrRemove(path,pair.Value);
                    applied.Add(pair.Key);
                    if(Util.HashFile(path)!=Digest(pair.Value))throw new IOException("写入回读不一致："+pair.Key);
                    if(applied.Count==failAfter)throw new IOException("升级故障注入测试");
                    if(progress!=null)progress(40+45*applied.Count/Math.Max(1,edits.Count),"正在恢复官方文件并移除 ZML…");
                }
                if(Util.HashFile(statePath)!=Util.Hash(receipt))throw new IOException("安装状态已变化。");
                Util.WriteJson(statePath,state);
            } catch {
                foreach(var relative in applied.AsEnumerable().Reverse()) {
                    var path=Util.Under(state.Root,relative);
                    if(Util.HashFile(path)==Digest(edits[relative]))WriteOrRemove(path,undo[relative]);
                }
                throw;
            }
        }
        static void RemoveInstalled(InstallState state,Action<int,string> progress) {
            var receipt=File.ReadAllBytes(Util.StatePath(state.Root));
            var plan=Inspect(state);
            var edits=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach(var f in state.Files.AsEnumerable().Reverse()) {
                var current=plan.Current[f.Path];
                // A clean page from the updater or an absent version is already
                // unintegrated. Restoring its previous backup would downgrade it.
                if(IsPage(f.Path) && current!=f.After)continue;
                var target=f.Path==Entry?plan.Official:Baseline(state,f);
                if(current!=Digest(target))edits[f.Path]=target;
            }
            state.Status="uninstalled";
            ApplyChanges(state,plan,edits,receipt,Int32.MaxValue,progress);
        }
    }
}
