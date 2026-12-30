using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace ZmlSetup {
    public static partial class InstallEngine {
        public const string Marker="<!-- ZML launcher integration v1 -->";
        public static List<string> WebPages(string root) {
            var pages=new List<string>();
            foreach(var dir in Directory.GetDirectories(root).OrderBy(s=>s,StringComparer.OrdinalIgnoreCase)) {
                if(!Regex.IsMatch(Path.GetFileName(dir), @"^\d+\.\d+\.\d+(\.\d+)?$")) continue;
                var page=Util.Under(root,Path.GetFileName(dir)+"\\res\\web\\index.html");
                if (!File.Exists(page)) continue;
                var html=File.ReadAllText(page, Util.Utf8);
                if(html.Length>128*1024 || !html.Contains("qwebchannel.js") || !html.Contains("id=\"root\"") || !html.Contains("</body>"))
                    throw new IOException("启动器网页结构不兼容："+page);
                pages.Add(page.Substring(root.TrimEnd('\\').Length+1));
            }
            if(pages.Count==0) throw new IOException("未找到支持的 Qt WebEngine 启动器界面。请选择含 Launcher.exe 和版本号子目录的启动器目录。");
            return pages;
        }
        public static string SuggestedGame(string root) { return Path.Combine(root,"games","Endfield Game","Endfield.exe"); }
        public static Dictionary<string,byte[]> Payload(Stream stream) {
            var files=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
            long total=0;
            using(var zip=new ZipArchive(stream,ZipArchiveMode.Read)) foreach(var e in zip.Entries) {
                if(e.FullName.EndsWith("/")) continue;
                var path=e.FullName.Replace('/','\\');
                if(path.StartsWith("mods\\",StringComparison.OrdinalIgnoreCase)) throw new IOException("安装器不允许携带模组，请单独安装模组包。");
                if(path.StartsWith("\\") || path.Contains(":") || path.Split('\\').Any(x=>x==".." || x=="." || x.Length==0) || files.ContainsKey(path) || e.Length>128*1024*1024 || (total+=e.Length)>512*1024*1024)
                    throw new IOException("安装包条目无效");
                using(var s=e.Open()) using(var m=new MemoryStream()) { s.CopyTo(m); files.Add(path,m.ToArray()); }
            }
            foreach(var required in new[]{"ZMLModLoader.exe","ZMLRuntime.dll","ZMLNativeLaunch.dll","ZMLLauncherOptions.dll","ZMLUninstall.exe","Qt-LICENSE.txt","lua\\zml.lua","ZMLLauncherBridge.exe","web\\zml-client.js","web\\zml-client.css"})
                if(!files.ContainsKey(required)) throw new IOException("安装包缺少 "+required);
            return files;
        }
        static int FreePort() { var l=new TcpListener(IPAddress.Loopback,0); l.Start(); var p=((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
        static void GrantOwner(string path) {
            var acl=Directory.GetAccessControl(path);
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.Modify, InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.SetAccessControl(path,acl);
        }
        static void Restore(InstallState state, Action<int,string> progress=null) {
            // Validate files before restore
            foreach(var f in state.Files) {
                var hash=Util.HashFile(Util.Under(state.Root,f.Path));
                if(hash!=f.After && hash!=f.Before) throw new IOException("恢复遇到外部更改："+f.Path);
                if(f.Before!=null && Util.HashFile(Util.Under(state.Root,f.Backup))!=f.Before) throw new IOException("恢复备份损坏："+f.Path);
            }
            int restored=0;
            foreach(var f in state.Files.AsEnumerable().Reverse()) {
                var path=Util.Under(state.Root,f.Path);
                if(f.Before==null) { if(File.Exists(path)) File.Delete(path); }
                else Util.Atomic(path,File.ReadAllBytes(Util.Under(state.Root,f.Backup)));
                if(progress!=null)progress(40+45*(++restored)/Math.Max(1,state.Files.Count),"正在恢复官方文件并移除 ZML（"+restored+"/"+state.Files.Count+"）…");
            }
        }
        public static void Uninstall(string root, Action<int,string> progress=null) {
            root=Path.GetFullPath(root).TrimEnd('\\'); Util.NoLinks(root); Util.CheckLauncherClosed(root);
            var state=Util.State(root);
            if(progress!=null)progress(40,"正在核验官方文件与恢复备份…");
            RemoveInstalled(state,progress);
            if(progress!=null)progress(90,"官方启动器已恢复，正在保留模组与私人数据…");
            // Preserve installed mods and user settings
        }
        public static void PreflightUninstall(string root) { Inspect(Util.State(root)); }
        // Archive residual directory
        public static string CleanUninstall(string root, Action<int,string> progress=null) {
            root=Path.GetFullPath(root).TrimEnd('\\');
            Uninstall(root,progress);
            var source=Util.Under(root,"ZML");
            var archive=Util.Under(root,"ZML-uninstalled-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,8));
            Directory.Move(source,archive);
            if(progress!=null)progress(100,"ZML 已卸载，官方启动器已恢复。");
            return archive;
        }
        public static void UpdateUi(string root, Dictionary<string,byte[]> payload) {
            // Hot-update assets on disk
            root=Path.GetFullPath(root).TrimEnd('\\'); Util.NoLinks(root);
            var state=Util.State(root);
            if(state.Status!="installed") throw new IOException("没有完成的启动器集成");
            var pages=state.Files.Where(f=>f.Path.EndsWith("\\res\\web\\index.html",StringComparison.OrdinalIgnoreCase)).Select(f=>f.Path).ToList();
            Repair(state,pages,payload,strict:true);
        }
        public static void UpgradeLauncher(string root, Dictionary<string,byte[]> payload, int failAfter=Int32.MaxValue) {
            root=Path.GetFullPath(root).TrimEnd('\\'); Util.NoLinks(root); Util.CheckLauncherClosed(root);
            var state=Util.State(root);
            if(state.Status!="installed") throw new IOException("没有完成的启动器集成");
            Repair(state,WebPages(root),payload,true,failAfter);
        }
        public static void Install(string root, string game, Dictionary<string,byte[]> payload, bool includeMods, int failAfter=Int32.MaxValue, bool validate=true,bool updateComponents=false) {
            root=Path.GetFullPath(root).TrimEnd('\\'); game=Path.GetFullPath(game);
            if(payload.Keys.Any(k=>k.StartsWith("mods\\",StringComparison.OrdinalIgnoreCase))) throw new IOException("安装器不允许携带模组");
            Util.NoLinks(root); Util.NoLinks(game); Util.CheckLauncherClosed(root);
            if(!File.Exists(Util.Under(root,Entry)) && !File.Exists(Util.StatePath(root))) throw new IOException("目录中没有 Launcher.exe");
            if(Path.GetFileName(game)!="Endfield.exe" || !File.Exists(game)) throw new IOException("请选择实际的 Endfield.exe");
            var pages=WebPages(root);
            var statePath=Util.StatePath(root);
            if(File.Exists(statePath)) {
                var previous=Util.State(root);
                if(previous.Status=="installing") { Restore(previous); previous.Status="uninstalled"; Util.WriteJson(statePath,previous); }
                else if(previous.Status=="installed") {
                    var restoreEntry=Util.HashFile(Util.Under(root,Entry))!=previous.Files.Single(f=>f.Path==Entry).After;
                    Repair(previous,pages,payload,updateComponents || restoreEntry || game!=previous.Game,failAfter,game);
                    return;
                }
            }
            var zml=Util.Under(root,"ZML");
            if(!File.Exists(Util.Under(root,Entry)))throw new IOException("缺少官方入口，无法进行首次安装。");
            if(Directory.Exists(zml) && Directory.GetFiles(zml).Any(p=>Path.GetFileName(p)!="launcher-state.json")) {
                if(!File.Exists(statePath) || Util.State(root).Status!="uninstalled") throw new IOException("ZML 目录已存在且不是本安装器管理的安装，未覆盖。");
            }
            Directory.CreateDirectory(zml); GrantOwner(zml);
            var state=new InstallState { Root=root,Game=game,Status="installing",Port=FreePort() };
            var key=new byte[32]; using(var rng=RandomNumberGenerator.Create()) rng.GetBytes(key); state.Token=BitConverter.ToString(key).Replace("-","").ToLowerInvariant();
            var edits=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach(var f in payload) {
                if(f.Key.StartsWith("web\\",StringComparison.OrdinalIgnoreCase) || f.Key=="ZMLLauncherBridge.exe") continue;
                if(f.Key.StartsWith("mods\\",StringComparison.OrdinalIgnoreCase)) {
                    if(!includeMods) continue;
                    // Preserve existing mods on reinstall
                    var pieces=f.Key.Split('\\');
                    var modDir=Util.Under(root,"ZML\\mods\\"+pieces[1]);
                    if(Directory.Exists(modDir) && Directory.EnumerateFileSystemEntries(modDir).Any()) continue;
                    edits.Add("ZML\\"+f.Key,f.Value); continue;
                }
                edits.Add("ZML\\"+f.Key,f.Value);
            }
            // GetPrivateProfileStringW expects UTF-16 BOM for non-ANSI paths.
            edits.Add(Ini,LoaderConfig(game,Util.Hash(payload["ZMLLauncherBridge.exe"])));
            var original=Util.Under(root,"Launcher.zml-original.exe");
            if(File.Exists(original)) throw new IOException("Launcher.zml-original.exe 已存在，未覆盖。");
            edits.Add("Launcher.zml-original.exe",File.ReadAllBytes(Util.Under(root,"Launcher.exe")));
            foreach(var page in pages) AddWeb(state,edits,page,payload);
            edits.Add("Launcher.exe",payload["ZMLLauncherBridge.exe"]);
            // Backup files before installation
            var batch=Guid.NewGuid().ToString("N");
            foreach(var pair in edits) {
                var path=Util.Under(root,pair.Key);
                if(pair.Key.StartsWith("ZML\\mods\\",StringComparison.OrdinalIgnoreCase) && File.Exists(path)) throw new IOException("模组文件冲突："+path);
                var item=new OwnedFile { Path=pair.Key, Before=Util.HashFile(path), After=Util.Hash(pair.Value) };
                if(item.Before!=null) { item.Backup="ZML\\backups\\"+batch+"\\"+pair.Key; Util.Atomic(Util.Under(root,item.Backup),File.ReadAllBytes(path)); }
                if(!pair.Key.StartsWith("ZML\\mods\\",StringComparison.OrdinalIgnoreCase)) state.Files.Add(item);
            }
            Util.WriteJson(statePath,state);
            int count=0; var appliedMods=new List<string>();
            try {
                foreach(var pair in edits) {
                    Util.Atomic(Util.Under(root,pair.Key),pair.Value);
                    if(pair.Key.StartsWith("ZML\\mods\\",StringComparison.OrdinalIgnoreCase)) appliedMods.Add(pair.Key);
                    if(++count==failAfter) throw new IOException("安装故障注入测试");
                }
                Directory.CreateDirectory(Util.Under(root,"ZML\\mods"));
                if(validate) Util.Validate(root,game);
                state.Status="installed"; Util.WriteJson(statePath,state);
            } catch {
                Restore(state);
                foreach(var name in appliedMods) { var path=Util.Under(root,name); if(Util.HashFile(path)==Util.Hash(edits[name])) File.Delete(path); }
                state.Status="uninstalled"; Util.WriteJson(statePath,state); throw;
            }
        }
        static byte[] Endpoint(InstallState state) {
            return Util.Utf8.GetBytes("window.ZML_LAUNCHER="+Util.Json(new { endpoint="http://127.0.0.1:"+state.Port,token=state.Token })+";\n");
        }
        static void AddWeb(InstallState state, Dictionary<string,byte[]> edits, string page, Dictionary<string,byte[]> payload) {
            var html=File.ReadAllText(Util.Under(state.Root,page),Util.Utf8);
            if(!CleanPage(html)) throw new IOException("界面中存在未登记的 ZML 扩展："+page);
            var dir=Path.GetDirectoryName(page);
            var injection=Marker+"<link rel=\"stylesheet\" href=\"./zml-client.css\"><script src=\"./zml-endpoint.js\"></script><script defer src=\"./zml-client.js\"></script>";
            edits[page]=Util.Utf8.GetBytes(html.Replace("</body>",injection+"</body>"));
            edits[Path.Combine(dir,"zml-endpoint.js")]=Endpoint(state);
            edits[Path.Combine(dir,"zml-client.js")]=payload["web\\zml-client.js"];
            edits[Path.Combine(dir,"zml-client.css")]=payload["web\\zml-client.css"];
        }

        // Input paths are derived from a checked receipt, the installer payload
        // or WebPages. Never discover executables to run from the version folders.
        static void Repair(InstallState state,List<string> pages,Dictionary<string,byte[]> payload,
                bool upgradeBridge=false,int failAfter=Int32.MaxValue,string game=null,bool strict=false,bool startup=false) {
            var receipt=File.ReadAllBytes(Util.StatePath(state.Root));
            var plan=Inspect(state,strict);
            var edits=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
            var baselines=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
            var root=state.Root;
            var entry=state.Files.Single(f=>f.Path==Entry);
            var bridge=upgradeBridge?payload["ZMLLauncherBridge.exe"]:null;
            if(plan.Current[Entry]!=entry.After && bridge==null)throw new IOException("官方入口已更新，请运行安装器“安装 / 修复”。");
            if(plan.Replaced) {
                baselines[Entry]=plan.Official;
                state.Files.Single(f=>f.Path==Original).After=plan.Hash;
            }
            if(bridge!=null && plan.Current[Entry]!=Util.Hash(bridge))edits[Entry]=bridge;
            if(plan.Current[Original]!=plan.Hash)edits[Original]=plan.Official;
            if(game!=null)state.Game=game;
            if(upgradeBridge) {
                foreach(var pair in payload) {
                    if(pair.Key.StartsWith("web\\",StringComparison.OrdinalIgnoreCase) || pair.Key=="ZMLLauncherBridge.exe")continue;
                    var relative="ZML\\"+pair.Key;
                    // Existing receipts explicitly enumerate payload paths. Only
                    // add components known to this version on a legacy upgrade.
                    if(!plan.Current.ContainsKey(relative) &&
                        !new[]{"ZMLNativeLaunch.dll","ZMLLauncherOptions.dll","ZMLUninstall.exe","Qt-LICENSE.txt","docs\\RUNTIME_TOGGLE.md"}.Contains(pair.Key))
                        continue;
                    edits[relative]=pair.Value;
                }
                edits[Ini]=LoaderConfig(state.Game,Util.Hash(bridge));
            }
            foreach(var old in plan.Removed) {
                var dir=Path.GetDirectoryName(old);
                foreach(var item in state.Files.Where(f=>Path.GetDirectoryName(f.Path)==dir).ToArray()) {
                    // Missing pages stay absent. Restore/delete only still-owned sidecars.
                    if(item.Path!=old && plan.Current[item.Path]!=null)edits[item.Path]=Baseline(state,item);
                    state.Files.Remove(item);
                }
            }
            foreach(var page in pages) {
                var existing=state.Files.SingleOrDefault(f=>f.Path==page);
                var current=Util.HashFile(Util.Under(root,page));
                if(existing==null || current!=existing.After) {
                    if(existing!=null && plan.Current[page]!=current)throw new IOException("启动器页面在检查时改变。");
                    var source=VerifiedBytes(Util.Under(root,page),current);
                    if(!CleanPage(Util.Utf8.GetString(source)))throw new IOException("网页已有未登记扩展或结构不兼容："+page);
                    plan.Current[page]=current;
                    baselines[page]=source;
                    AddWeb(state,edits,page,payload);
                } else {
                    var dir=Path.GetDirectoryName(page);
                    foreach(var name in new[]{"zml-client.js","zml-client.css"}) {
                        var relative=Path.Combine(dir,name);
                        if(!startup || !File.Exists(Util.Under(root,relative)))edits[relative]=payload["web\\"+name];
                    }
                    var endpoint=Path.Combine(dir,"zml-endpoint.js");
                    if(!File.Exists(Util.Under(root,endpoint)))edits[endpoint]=Endpoint(state);
                }
            }
            var batch=@"ZML\backups\"+Guid.NewGuid().ToString("N")+@"\";
            foreach(var pair in edits.ToArray()) {
                var path=Util.Under(root,pair.Key);
                string observed;
                if(!plan.Current.TryGetValue(pair.Key,out observed)) {
                    if(File.Exists(path) || Directory.Exists(path))throw new IOException("新组件路径已被占用："+pair.Key);
                    plan.Current[pair.Key]=null;
                }
                var existing=state.Files.SingleOrDefault(f=>f.Path==pair.Key);
                bool retired=plan.Removed.Any(page=>Path.GetDirectoryName(page)==Path.GetDirectoryName(pair.Key));
                if(!retired) {
                    if(existing==null) {
                        existing=new OwnedFile {Path=pair.Key};
                        state.Files.Add(existing);
                    }
                    existing.After=Util.Hash(pair.Value);
                }
                if(observed==Digest(pair.Value))edits.Remove(pair.Key);
            }
            foreach(var pair in baselines) {
                var f=state.Files.Single(item=>item.Path==pair.Key);
                f.Before=Util.Hash(pair.Value);f.Backup=batch+pair.Key;
                Util.Atomic(Util.Under(root,f.Backup),pair.Value);
            }
            if(edits.Count==0 && baselines.Count==0 && plan.Removed.Count==0)return;
            ApplyChanges(state,plan,edits,receipt,failAfter);
        }

        // Called only by the first bridge before starting the vendor application.
        // Embedded web assets come from our own build, never an updated web folder.
        internal static InstallState RefreshOfficial(InstallState state,Dictionary<string,byte[]> web) {
            var pages=WebPages(state.Root);
            Repair(state,pages,web,startup:true);
            return Util.State(state.Root);
        }
    }
}
