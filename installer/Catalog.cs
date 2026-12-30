using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace ZmlSetup {
    public class ModRow {
        public string id, name, version, description, authors, icon, error, folder;
        public bool enabled;
        public string[] tags, depends;
        public string Manifest;
        public byte[] Original;
    }
    public class ToggleWrite { public string path, before, after; }
    public class Catalog {
        public readonly InstallState State;
        readonly object gate=new object();
        public Catalog(InstallState state) { State=state; Recover(); }
        public string ModsRoot { get { return Util.Under(State.Root,"ZML\\mods"); } }
        static readonly Regex Id=new Regex(@"^[a-z0-9._-]{1,96}$");
        static string[] Split(string value) { return value.Split(',').Select(s=>s.Trim()).Where(s=>s.Length>0).Distinct().ToArray(); }
        static bool ValidId(string id) { return id!="." && id!=".." && Id.IsMatch(id); }
        static readonly object networkGate=new object();
        internal static HttpWebRequest CreateRequest(string url) {
            // The Framework compiler's unannotated EXEs default to SSL3/TLS1.0,
            // unlike PowerShell. GitHub requires TLS1.2. Keep OS defaults and
            // any newer protocols supplied by the host unchanged.
            lock(networkGate) {
                var protocols=ServicePointManager.SecurityProtocol;
                if(protocols!=(SecurityProtocolType)0 && (protocols & SecurityProtocolType.Tls12)==0)
                    ServicePointManager.SecurityProtocol=protocols | SecurityProtocolType.Tls12;
            }
            return (HttpWebRequest)WebRequest.Create(url);
        }
        public List<ModRow> Scan() {
            var rows=new List<ModRow>();
            Util.NoLinks(ModsRoot); Directory.CreateDirectory(ModsRoot);
            foreach(var dir in Directory.GetDirectories(ModsRoot).OrderBy(s=>s)) {
                if(rows.Count>=256) throw new IOException("模组数量超过 256 个");
                var row=new ModRow {folder=Path.GetFileName(dir),id=Path.GetFileName(dir),name=Path.GetFileName(dir),tags=new string[0],depends=new string[0]};
                var ini=Path.Combine(dir,"mod.ini");
                if(!File.Exists(ini)) continue;
                row.Manifest=ini;
                try {
                    Util.NoLinks(ini);
                    if(new FileInfo(ini).Length>16384) throw new IOException("mod.ini 超过 16 KiB");
                    row.Original=File.ReadAllBytes(ini);
                    var dict=new Dictionary<string,string>(); string section="";
                    foreach(var raw in Util.Utf8.GetString(row.Original).Split('\n')) {
                        var line=raw.Trim(); if(line=="" || line[0]=='#' || line[0]==';') continue;
                        if(line.StartsWith("[") && line.EndsWith("]")) { section=line.Substring(1,line.Length-2); if(section!="mod") throw new IOException("未知 manifest 节"); continue; }
                        var at=line.IndexOf('='); if(section!="mod" || at<0) throw new IOException("manifest 格式错误");
                        var key=line.Substring(0,at).Trim();
                        if(!new[]{"id","name","library","enabled","api","version","description","authors","tags","icon","config","config_entry","config_menu","depends","runtime_toggle"}.Contains(key)) throw new IOException("未知 manifest 字段："+key);
                        dict.Add(key,line.Substring(at+1).Trim());
                    }
                    Func<string,string> get=k=>dict.ContainsKey(k)?dict[k]:"";
                    row.id=get("id"); if(!ValidId(row.id)) throw new IOException("模组 id 无效");
                    row.name=get("name")==""?row.id:get("name"); row.version=get("version"); row.description=get("description"); row.authors=get("authors");
                    if(get("api")!="1") throw new IOException("不支持的模组 API");
                    if(get("enabled")!="true" && get("enabled")!="false") throw new IOException("enabled 必须为 true/false");
                    row.enabled=get("enabled")=="true";
                    if(dict.ContainsKey("runtime_toggle") && get("runtime_toggle")!="true" && get("runtime_toggle")!="false") throw new IOException("runtime_toggle 必须为 true/false");
                    if(dict.ContainsKey("depends")) {
                        var deps=get("depends").Split(',').Select(x=>x.Trim()).ToArray();
                        if(deps.Length>32 || deps.Any(x=>!ValidId(x) || x==row.id) || deps.Distinct().Count()!=deps.Length) throw new IOException("依赖声明无效");
                        row.depends=deps;
                    }
                    row.tags=Split(get("tags")); if(row.tags.Length>16) throw new IOException("标签过多");
                    var library=get("library");
                    if(library=="" || library!=Path.GetFileName(library) || !library.EndsWith(".dll",StringComparison.Ordinal) || !File.Exists(Util.Under(dir,library))) throw new IOException("缺少本地 DLL");
                    foreach(var asset in new[]{"config","config_entry","icon"}) if(get(asset)!="") {
                        var path=Util.Under(dir,get(asset)); if(!File.Exists(path)) throw new IOException("缺少 "+asset);
                        var extension=asset=="config"?".ini":asset=="config_entry"?".lua":".png";
                        if(Path.GetExtension(path)!=extension) throw new IOException("资源扩展名不符");
                    }
                    if(get("icon")!="") {
                        var path=Util.Under(dir,get("icon"));
                        if(new FileInfo(path).Length<=256*1024) row.icon="data:image/png;base64,"+Convert.ToBase64String(File.ReadAllBytes(path));
                    }
                } catch(Exception e) { row.error=e.Message; }
                rows.Add(row);
            }
            foreach(var group in rows.GroupBy(x=>x.id).Where(x=>x.Count()>1)) foreach(var row in group) row.error="重复的模组 id";
            return rows;
        }
        static string Revision(List<ModRow> rows) { return Util.Hash(Util.Utf8.GetBytes(String.Join("\n",rows.Select(r=>r.folder+":"+(r.Original!=null?Util.Hash(r.Original):new FileInfo(r.Manifest).Length+":"+new FileInfo(r.Manifest).LastWriteTimeUtc.Ticks))))); }
        public object Listing() { lock(gate) { var rows=Scan(); return new {revision=Revision(rows),mods=rows.Select(r=>new {r.id,r.name,r.version,r.description,r.authors,r.icon,r.error,r.enabled,r.tags,r.depends}),game=State.Game}; } }
        static List<ModRow> Plan(List<ModRow> rows, string id, bool enabled) {
            if(rows.Any(r=>r.error!=null)) throw new IOException("请先修复列表中的无效模组");
            var map=rows.ToDictionary(r=>r.id);
            if(!map.ContainsKey(id)) throw new IOException("模组不存在");
            var planned=new List<ModRow>(); var visiting=new HashSet<string>(); var done=new HashSet<string>();
            Action<ModRow> visit=null;
            visit=r=> {
                if(!visiting.Add(r.id)) { if(enabled) throw new IOException("模组依赖循环"); return; }
                if(enabled) foreach(var dep in r.depends) {
                    if(!map.ContainsKey(dep)) throw new IOException("缺少依赖："+r.id+" → "+dep);
                    if(!done.Contains(dep)) visit(map[dep]);
                } else foreach(var other in rows.Where(m=>m.enabled && m.depends.Contains(r.id))) if(!done.Contains(other.id)) visit(other);
                visiting.Remove(r.id); done.Add(r.id);
                if(r.enabled!=enabled) planned.Add(r);
            };
            visit(map[id]); return planned;
        }
        public object Toggle(string id, bool enabled, string revision, bool apply, bool validate=true, int failAfter=Int32.MaxValue) {
            lock(gate) {
                var rows=Scan(); var hash=Revision(rows);
                if(revision!=hash) throw new IOException("模组目录已改变，请刷新后重试");
                var plan=Plan(rows,id,enabled);
                if(!apply) return new {revision=hash,changes=plan.Select(r=>new {r.id,r.name,enabled})};
                var writes=plan.Select(r=>new ToggleWrite {path=Path.GetFileName(Path.GetDirectoryName(r.Manifest))+"\\mod.ini",before=Convert.ToBase64String(r.Original),after=Convert.ToBase64String(Util.Utf8.GetBytes(Regex.Replace(Util.Utf8.GetString(r.Original),@"(?m)^(\s*enabled\s*=\s*)(true|false)(\s*)$",m=>m.Groups[1].Value+(enabled?"true":"false")+m.Groups[3].Value)))}).ToList();
                if(writes.Count==0) return Listing();
                var journal=Util.Under(State.Root,"ZML\\toggle-journal.json");
                Util.WriteJson(journal,writes);
                try {
                    int n=0;
                    foreach(var w in writes) { Util.Atomic(Util.Under(ModsRoot,w.path),Convert.FromBase64String(w.after)); if(++n==failAfter) throw new IOException("切换故障注入测试"); }
                    if(validate) Util.Validate(State.Root,State.Game);
                    File.Delete(journal);
                } catch { Recover(); throw; }
                return Listing();
            }
        }
        public void Recover() {
            var journal=Util.Under(State.Root,"ZML\\toggle-journal.json");
            if(!File.Exists(journal)) return;
            var writes=Util.ReadJson<List<ToggleWrite>>(journal);
            if(writes.Count>256) throw new IOException("无效切换日志");
            foreach(var w in writes) {
                var old=Convert.FromBase64String(w.before); var next=Convert.FromBase64String(w.after);
                if(old.Length>16384 || next.Length>16384 || Path.GetFileName(w.path)!="mod.ini") throw new IOException("无效切换日志");
                var hash=Util.HashFile(Util.Under(ModsRoot,w.path));
                if(hash!=Util.Hash(old) && hash!=Util.Hash(next)) throw new IOException("模组已被外部修改；未覆盖："+w.path);
            }
            foreach(var w in writes) Util.Atomic(Util.Under(ModsRoot,w.path),Convert.FromBase64String(w.before));
            File.Delete(journal);
        }
        public void OpenFolder() { System.Diagnostics.Process.Start("explorer.exe",Util.Quote(ModsRoot)); }
        public static Action<string> GlobalUrlOpener;
        public Action<string> UrlOpener;
        public void OpenUrl(string url) {
            if (string.IsNullOrEmpty(url)) throw new IOException("无效的链接地址");
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) {
                throw new IOException("仅允许打开 http/https 链接");
            }
            if (UrlOpener != null) { UrlOpener(uri.AbsoluteUri); return; }
            if (GlobalUrlOpener != null) { GlobalUrlOpener(uri.AbsoluteUri); return; }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        static void SafeDelete(string dir) {
            if (!Directory.Exists(dir)) return;
            try {
                foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(dir, true);
            } catch {}
        }
        public object GetIndex(string url = null) {
            lock(gate) {
                string targetUrl = string.IsNullOrEmpty(url) ? "https://raw.githubusercontent.com/sakevel/Endfield-ModIndex/main/index.json" : url;
                string json = null;
                if (targetUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || targetUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) {
                    try {
                        var req = CreateRequest(targetUrl);
                        req.Timeout = 5000;
                        req.ReadWriteTimeout = 5000;
                        req.UserAgent = "ZML-Client";
                        using (var resp = req.GetResponse())
                        using (var stream = resp.GetResponseStream())
                        using (var reader = new StreamReader(stream, Util.Utf8)) {
                            json = reader.ReadToEnd();
                        }
                        if (!string.IsNullOrEmpty(json)) {
                            try {
                                var cachePath = Util.Under(State.Root, "ZML\\index-cache.json");
                                Util.Atomic(cachePath, Util.Utf8.GetBytes(json));
                            } catch {}
                        }
                    } catch {
                        json = null;
                    }
                } else if (File.Exists(targetUrl)) {
                    json = File.ReadAllText(targetUrl, Util.Utf8);
                }

                if (string.IsNullOrEmpty(json)) {
                    string userProjects = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "CLionProjects");
                    string devPath = Path.Combine(userProjects, "Endfield-ModIndex", "index.json");
                    string cachePath = Path.Combine(State.Root, "ZML\\index-cache.json");
                    if (File.Exists(devPath)) {
                        json = File.ReadAllText(devPath, Util.Utf8);
                    } else if (File.Exists(cachePath)) {
                        json = File.ReadAllText(cachePath, Util.Utf8);
                    }
                }

                if (string.IsNullOrEmpty(json)) {
                    throw new IOException("无法获取模组索引，请检查网络连接");
                }

                var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
                return serializer.Deserialize<object>(json);
            }
        }
        public object CheckUpdate(string releasesUrl = null) {
            lock(gate) {
                const string currentVersion = ReleaseVersion.Current;
                string url = string.IsNullOrEmpty(releasesUrl) ? "https://api.github.com/repos/sakevel/Endfield-ModLoader/releases/latest" : releasesUrl;
                string json = null;
                if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) {
                    try {
                        var req = CreateRequest(url);
                        req.Timeout = 5000;
                        req.ReadWriteTimeout = 5000;
                        req.UserAgent = "ZML-Client";
                        using (var resp = req.GetResponse())
                        using (var stream = resp.GetResponseStream())
                        using (var reader = new StreamReader(stream, Util.Utf8)) {
                            json = reader.ReadToEnd();
                        }
                    } catch {}
                } else if (File.Exists(url)) {
                    json = File.ReadAllText(url, Util.Utf8);
                }

                if (!string.IsNullOrEmpty(json)) {
                    try {
                        var serializer = new JavaScriptSerializer();
                        var data = serializer.Deserialize<Dictionary<string, object>>(json);
                        if (data != null && data.ContainsKey("tag_name") && data["tag_name"] is string) {
                            string tag = (string)data["tag_name"];
                            string latestVer = tag.TrimStart('v', 'V');
                            string releaseUrl = data.ContainsKey("html_url") && data["html_url"] is string ? (string)data["html_url"] : "https://github.com/sakevel/Endfield-ModLoader/releases";
                            bool hasUpdate = CompareVersions(latestVer, currentVersion) > 0;
                            return new {
                                current = currentVersion,
                                latest = latestVer,
                                has_update = hasUpdate,
                                url = releaseUrl,
                                title = data.ContainsKey("name") && data["name"] is string ? (string)data["name"] : ("ZML " + tag)
                            };
                        }
                    } catch {}
                }

                try {
                    var index = GetIndex() as Dictionary<string, object>;
                    if (index != null && index.ContainsKey("loader") && index["loader"] is Dictionary<string, object>) {
                        var loader = (Dictionary<string, object>)index["loader"];
                        if (loader.ContainsKey("version") && loader["version"] is string) {
                            string latestVer = ((string)loader["version"]).TrimStart('v', 'V');
                            string releaseUrl = loader.ContainsKey("url") && loader["url"] is string ? (string)loader["url"] : "https://github.com/sakevel/Endfield-ModLoader/releases";
                            bool hasUpdate = CompareVersions(latestVer, currentVersion) > 0;
                            return new {
                                current = currentVersion,
                                latest = latestVer,
                                has_update = hasUpdate,
                                url = releaseUrl,
                                title = "ZML v" + latestVer
                            };
                        }
                    }
                } catch {}

                return new {
                    current = currentVersion,
                    latest = currentVersion,
                    has_update = false,
                    url = "https://github.com/sakevel/Endfield-ModLoader/releases"
                };
            }
        }
        static int CompareVersions(string a, string b) {
            try {
                var va = new Version(a);
                var vb = new Version(b);
                return va.CompareTo(vb);
            } catch {
                return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }
        public object InstallRemote(string id, string assetUrl, string sha256) {
            lock(gate) {
                if (!ValidId(id)) throw new IOException("模组 id 无效");
                byte[] zipBytes = null;
                if (!string.IsNullOrEmpty(assetUrl) && (assetUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || assetUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))) {
                    try {
                        var req = CreateRequest(assetUrl);
                        req.Timeout = 15000;
                        req.ReadWriteTimeout = 30000;
                        req.UserAgent = "ZML-Client";
                        using (var resp = req.GetResponse())
                        using (var ms = new MemoryStream()) {
                            using (var stream = resp.GetResponseStream()) {
                                byte[] buffer = new byte[16384];
                                int read;
                                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
                                    ms.Write(buffer, 0, read);
                                }
                            }
                            zipBytes = ms.ToArray();
                        }
                    } catch {
                        zipBytes = null;
                    }
                } else if (!string.IsNullOrEmpty(assetUrl) && File.Exists(assetUrl)) {
                    zipBytes = File.ReadAllBytes(assetUrl);
                }

                if (zipBytes == null && !string.IsNullOrEmpty(assetUrl)) {
                    string fileName = null;
                    try {
                        var uri = new Uri(assetUrl);
                        fileName = Path.GetFileName(uri.LocalPath);
                    } catch {
                        fileName = Path.GetFileName(assetUrl);
                    }
                    if (!string.IsNullOrEmpty(fileName)) {
                        string userProjects = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "CLionProjects");
                        if (Directory.Exists(userProjects)) {
                            foreach (var repoDir in Directory.GetDirectories(userProjects)) {
                                var candidate = Path.Combine(repoDir, "dist", fileName);
                                if (File.Exists(candidate)) {
                                    zipBytes = File.ReadAllBytes(candidate);
                                    break;
                                }
                            }
                        }
                    }
                }

                if (zipBytes == null || zipBytes.Length == 0) {
                    throw new IOException("下载模组失败，请检查网络连接");
                }

                if (!string.IsNullOrEmpty(sha256)) {
                    var hash = Util.Hash(zipBytes);
                    if (!string.Equals(hash, sha256, StringComparison.OrdinalIgnoreCase)) {
                        throw new IOException("模组包 SHA-256 校验失败");
                    }
                }

                Util.NoLinks(ModsRoot);
                Directory.CreateDirectory(ModsRoot);
                // Both the CLI and the panel discover every mods/*/mod.ini.
                // Neither an incoming archive nor a rollback copy belongs there.
                var transaction = Guid.NewGuid().ToString("N");
                var stagingDir = Util.Under(State.Root, @"ZML\.mod-staging-" + transaction);
                if (Directory.Exists(stagingDir)) throw new IOException("临时安装目录已存在");
                Directory.CreateDirectory(stagingDir);
                try {
                    using (var ms = new MemoryStream(zipBytes))
                    using (var archive = new ZipArchive(ms, ZipArchiveMode.Read)) {
                        foreach (var entry in archive.Entries) {
                            if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\"))) continue;
                            var entryRel = entry.FullName.Replace('/', '\\');
                            var targetPath = Path.GetFullPath(Path.Combine(stagingDir, entryRel));
                            var prefix = Path.GetFullPath(stagingDir).TrimEnd('\\') + "\\";
                            if (!targetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                                throw new IOException("压缩包包含非法路径");
                            }
                            Directory.CreateDirectory(Path.GetDirectoryName(targetPath));
                            using (var entryStream = entry.Open())
                            using (var outStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None)) {
                                byte[] buf = new byte[8192];
                                int len;
                                while ((len = entryStream.Read(buf, 0, buf.Length)) > 0) {
                                    outStream.Write(buf, 0, len);
                                }
                            }
                        }
                    }

                    string modSource = stagingDir;
                    if (!File.Exists(Path.Combine(stagingDir, "mod.ini"))) {
                        var subdirs = Directory.GetDirectories(stagingDir);
                        var candidates = subdirs.Where(d => File.Exists(Path.Combine(d, "mod.ini"))).ToArray();
                        if (candidates.Length != 1) throw new IOException("模组包必须只包含一个模组");
                        modSource = candidates[0];
                    }

                    var iniPath = Path.Combine(modSource, "mod.ini");
                    var iniLines = File.ReadAllLines(iniPath);
                    string foundId = null;
                    foreach (var line in iniLines) {
                        var trimmed = line.Trim();
                        if (trimmed.StartsWith("id=", StringComparison.OrdinalIgnoreCase)) {
                            foundId = trimmed.Substring(3).Trim();
                            break;
                        }
                    }
                    if (string.IsNullOrEmpty(foundId) || !string.Equals(foundId, id, StringComparison.OrdinalIgnoreCase)) {
                        throw new IOException("模组 ID 不匹配");
                    }

                    var previous = Scan().Where(r => r.id == id).ToArray();
                    if (previous.Length > 1 || previous.Any(r => !String.IsNullOrEmpty(r.error)))
                        throw new IOException("原模组重复或损坏，请先检查模组目录");
                    var old = previous.SingleOrDefault();
                    var targetDir = Util.Under(ModsRoot, old == null ? id : old.folder);
                    var backupDir = Util.Under(State.Root, @"ZML\.mod-backups\" + id + "-" + transaction);
                    if (old == null && Directory.Exists(targetDir))
                        throw new IOException("目标目录已被占用，未覆盖：" + id);
                    if (old != null) {
                        // Preserve the user's toggle, not the package author's default.
                        var text = File.ReadAllText(iniPath, Util.Utf8);
                        var revised = Regex.Replace(text, @"(?m)^([ \t]*enabled[ \t]*=[ \t]*)(true|false)([ \t]*\r?)$",
                            m => m.Groups[1].Value + (old.enabled ? "true" : "false") + m.Groups[3].Value);
                        if (text != revised) Util.Atomic(iniPath, Util.Utf8.GetBytes(revised));
                        Directory.CreateDirectory(Path.GetDirectoryName(backupDir));
                        if (Util.HashFile(old.Manifest) != Util.Hash(old.Original))
                            throw new IOException("原模组状态已变化，请刷新后重试");
                        Directory.Move(targetDir, backupDir);
                    }

                    bool placed = false;
                    try {
                        Directory.Move(modSource, targetDir);
                        placed = true;
                        var rows = Scan();
                        var installed = rows.SingleOrDefault(r => r.id == id);
                        if (installed == null) throw new IOException("模组未被识别");
                        if (!string.IsNullOrEmpty(installed.error)) throw new IOException("模组校验错误：" + installed.error);
                        if (old != null && installed.enabled != old.enabled)
                            throw new IOException("无法保留模组启用状态");
                        // As in install-mod.ps1, retain the previous folder outside
                        // discovery. It may contain user files absent from the ZIP.
                        return Listing();
                    } catch {
                        // Never remove a directory put there by a concurrent writer.
                        if (placed) Directory.Move(targetDir, modSource);
                        if (old != null) Directory.Move(backupDir, targetDir);
                        throw;
                    }
                } finally {
                    SafeDelete(stagingDir);
                }
            }
        }
        public object Delete(string id) {
            lock(gate) {
                if (!ValidId(id)) throw new IOException("模组 id 无效");
                var rows = Scan();
                var target = rows.FirstOrDefault(r => r.id == id);
                if (target == null) throw new IOException("模组不存在");

                foreach (var other in rows.Where(m => m.error == null && m.enabled && m.depends.Contains(id))) {
                    try {
                        var plan = Plan(rows.Where(m => m.error == null).ToList(), other.id, false);
                        foreach (var r in plan) {
                            var iniPath = r.Manifest;
                            if (File.Exists(iniPath)) {
                                var content = File.ReadAllText(iniPath, Util.Utf8);
                                content = Regex.Replace(content, @"(?m)^(\s*enabled\s*=\s*)(true|false)(\s*)$", m => m.Groups[1].Value + "false" + m.Groups[3].Value);
                                Util.Atomic(iniPath, Util.Utf8.GetBytes(content));
                            }
                        }
                    } catch {}
                }

                var targetDir = Util.Under(ModsRoot, target.folder);
                if (!Directory.Exists(targetDir)) throw new IOException("模组目录不存在");

                var trashDir = Path.Combine(ModsRoot, ".trash-" + target.folder + "-" + Guid.NewGuid().ToString("N"));
                try {
                    Directory.Move(targetDir, trashDir);
                    SafeDelete(trashDir);
                } catch {
                    SafeDelete(targetDir);
                    if (Directory.Exists(trashDir)) SafeDelete(trashDir);
                }

                if (Directory.Exists(targetDir)) {
                    throw new IOException("无法删除模组文件夹，请检查文件是否被占用。");
                }

                return Listing();
            }
        }
    }
}

