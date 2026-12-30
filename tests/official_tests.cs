using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ZmlSetup {
    public static partial class InstallerTests {
        static string CliFixture(Dictionary<string,byte[]> files,string fixture) {
            var root=Fixture(fixture);
            var payload=new Dictionary<string,byte[]>(files,StringComparer.OrdinalIgnoreCase);
            payload["ZMLLauncherBridge.exe"]=File.ReadAllBytes(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"FixtureBridge.exe"));
            InstallEngine.Install(root,InstallEngine.SuggestedGame(root),payload,false);
            var state=Util.State(root);
            state.Game=Util.Under(root,@"games\ZmlCliOnlyFixture.exe");
            File.Copy(fixture,state.Game);
            var ini=state.Files.Single(f=>f.Path==@"ZML\loader.ini");
            var config=InstallEngine.LoaderConfig(state.Game,Util.Hash(payload["ZMLLauncherBridge.exe"]));
            Util.Atomic(Util.Under(root,ini.Path),config);ini.After=Util.Hash(config);
            Util.WriteJson(Util.StatePath(root),state);
            Util.WriteJson(Path.Combine(root,"local-index.json"),new {mods=new object[0]});
            Util.WriteJson(Path.Combine(root,"local-release.json"),new {tag_name="v"+ReleaseVersion.Current});
            File.WriteAllText(Path.Combine(root,"fixture-only"),"isolated");
            return root;
        }
        static void UpdateTests(Dictionary<string,byte[]> files,string fixture) {
            const string page=@"1.6.0\res\web\index.html";
            const string next=@"1.8.0\res\web\index.html";
            var clean=Util.Utf8.GetBytes("<html><body><div id=\"root\">new version</div><script src=\"qrc:///web/js/qwebchannel.js\"></script></body></html>");
            var root=Fixture(fixture);
            var game=InstallEngine.SuggestedGame(root);
            InstallEngine.Install(root,game,files,false);
            var before=Util.State(root);
            var ini=Util.Under(root,@"ZML\loader.ini");
            Check(File.ReadAllText(ini).Contains("bridge_sha256="+Util.Hash(files["ZMLLauncherBridge.exe"])),"installer pins the exact bridge for CLI startup");
            var oldDir=Util.Under(root,"1.6.0");
            Directory.Move(oldDir,Util.Under(root,"retired"));
            Util.Atomic(Util.Under(root,next),clean);
            var oldReceipt=Util.HashFile(Util.StatePath(root));
            Fails(()=>InstallEngine.Install(root,game,files,false,2),"injected failure during version migration");
            Check(oldReceipt==Util.HashFile(Util.StatePath(root)) && !Directory.Exists(oldDir) &&
                  Util.HashFile(Util.Under(root,next))==Util.Hash(clean) && !File.Exists(Util.Under(root,@"1.8.0\res\web\zml-client.js")),
                  "new version rollback preserves clean page, receipt, and deleted old directory");
            var updated=InstallEngine.RefreshOfficial(Util.State(root),BridgeProgram.WebAssets());
            Check(updated.Files.All(f=>!f.Path.StartsWith("1.6.0")) && updated.Token==before.Token &&
                updated.Port==before.Port && File.ReadAllText(Util.Under(root,next)).Contains(InstallEngine.Marker),
                "first bridge start rebinds new web version, retires deleted folders and preserves existing settings");
            var after=Util.HashFile(Util.StatePath(root));
            InstallEngine.RefreshOfficial(updated,BridgeProgram.WebAssets());
            Check(after==Util.HashFile(Util.StatePath(root)),"automatic reconciliation is idempotent");
            File.Delete(Util.Under(root,@"1.8.0\res\web\zml-endpoint.js"));
            InstallEngine.Install(root,game,files,false,updateComponents:true);
            Check(File.Exists(Util.Under(root,@"1.8.0\res\web\zml-endpoint.js")),"repair recreates missing registered panel endpoint");
            Util.Atomic(Util.Under(root,next),clean.Concat(new byte[]{10}).ToArray());
            InstallEngine.PreflightUninstall(root);
            InstallEngine.Uninstall(root);
            Check(File.ReadAllBytes(Util.Under(root,next)).SequenceEqual(clean.Concat(new byte[]{10})) &&
                !Directory.Exists(oldDir) && !File.Exists(Util.Under(root,@"1.8.0\res\web\zml-client.js")),
                "direct uninstall keeps newly updated clean HTML and does not resurrect retired versions");
            root=Fixture(fixture);game=InstallEngine.SuggestedGame(root);
            InstallEngine.Install(root,game,files,false);
            Directory.Move(Util.Under(root,"1.6.0"),Util.Under(root,"retired"));
            File.Delete(game);File.Delete(Util.Under(root,"Launcher.exe"));
            InstallEngine.PreflightUninstall(root);
            using(var capture=LauncherProcesses.Capture(root,true))Check(capture.Targets.Length==0,"uninstall discovery does not require a current game, page or entry");
            InstallEngine.Uninstall(root);
            Check(Util.HashFile(Util.Under(root,"Launcher.exe"))==Util.HashFile(fixture) &&
                  !File.Exists(Util.Under(root,page)),"missing launcher can be restored from intact receipt without reviving stale web files");
            root=Fixture(fixture);game=InstallEngine.SuggestedGame(root);
            InstallEngine.Install(root,game,files,false);
            var bad=Util.Under(root,"Launcher.zml-original.exe");
            File.AppendAllText(bad,"untrusted");
            var hash=Util.HashFile(bad);
            Fails(()=>InstallEngine.Install(root,game,files,false),"tampered vendor entry refused on repair");
            Fails(()=>InstallEngine.PreflightUninstall(root),"untrusted modified vendor copy not executed or silently removed");
            Check(Util.HashFile(bad)==hash,"unrecognized replacement retained byte-for-byte");
            var signed=Environment.GetEnvironmentVariable("ZML_TEST_VENDOR_ENTRY");
            if(String.IsNullOrEmpty(signed))return;
            // Only reads the locally supplied vendor file into throwaway copies;
            // no execution of that image and no vendor bytes in a package or log.
            var source=File.ReadAllBytes(signed);
            Check(Publisher.IsLauncher(signed,Util.Hash(source)),"Windows trust confirms the local vendor Launcher.exe (read only)");
            var rejected=Util.Under(area,"bad-signature.exe");
            try {
                var tampered=(byte[])source.Clone();
                tampered[tampered.Length/3]^=1;
                Util.Atomic(rejected,tampered);
                Check(!Publisher.IsLauncher(rejected,Util.Hash(tampered)),"changed vendor bytes cannot become trusted by updating only a digest");
            } finally {if(File.Exists(rejected))File.Delete(rejected);}
            var oldPackage=Environment.GetEnvironmentVariable("ZML_TEST_PREVIOUS_PAYLOAD");
            if(!String.IsNullOrEmpty(oldPackage)) {
                var sample=Fixture(fixture);
                try {
                    var entry=Util.Under(sample,"Launcher.exe");
                    var oldGame=InstallEngine.SuggestedGame(sample);
                    Util.Atomic(entry,source);
                    Dictionary<string,byte[]> old;
                    using(var stream=File.OpenRead(oldPackage))old=InstallEngine.Payload(stream);
                    InstallEngine.Install(sample,oldGame,old,false,validate:false);
                    var previous=Util.State(sample);
                    bool pinned=Environment.GetEnvironmentVariable("ZML_TEST_PREVIOUS_WITH_BRIDGE")=="1";
                    var prior=Environment.GetEnvironmentVariable("ZML_TEST_PREVIOUS_VERSION");
                    if(!pinned) {
                        var oldIni=previous.Files.Single(f=>f.Path==@"ZML\loader.ini");
                        var oldBytes=System.Text.Encoding.Unicode.GetBytes("\uFEFF[loader]\r\ngame="+oldGame+"\r\n");
                        Util.Atomic(Util.Under(sample,oldIni.Path),oldBytes);
                        oldIni.After=Util.Hash(oldBytes);
                        Util.WriteJson(Util.StatePath(sample),previous);
                    }
                    var marker=Util.Under(sample,@"ZML\mods\fixture-data\settings.ini");
                    Util.Atomic(marker,new byte[]{0,1,2});
                    var oldState=Util.HashFile(Util.StatePath(sample));
                    Fails(()=>InstallEngine.Install(sample,oldGame,files,false,failAfter:3,updateComponents:true),
                          "interrupted package migration");
                    Check(Util.HashFile(Util.StatePath(sample))==oldState &&
                        previous.Files.All(f=>f.After==Util.HashFile(Util.Under(sample,f.Path))) &&
                        File.ReadAllBytes(marker).SequenceEqual(new byte[]{0,1,2}),
                        "failed package migration restores the exact previous files, receipt and mod state");
                    InstallEngine.Install(sample,oldGame,files,false,updateComponents:true);
                    var nextState=Util.State(sample);
                    Check(nextState.Token==previous.Token && nextState.Port==previous.Port &&
                        nextState.Files.All(f=>f.After==Util.HashFile(Util.Under(sample,f.Path))) &&
                        nextState.Files.Single(f=>f.Path==@"ZML\ZMLModLoader.exe").After==Util.Hash(files["ZMLModLoader.exe"]) &&
                        File.ReadAllBytes(marker).SequenceEqual(new byte[]{0,1,2}),
                        (pinned?"v"+(prior??"0.6.0")+" with bridge":"legacy v0.5.0")+" to v"+ReleaseVersion.Current+": all receipt hashes verified and mod data intact");
                    var newState=Util.HashFile(Util.StatePath(sample));
                    InstallEngine.Install(sample,oldGame,files,false,updateComponents:true);
                    Check(newState==Util.HashFile(Util.StatePath(sample)) &&
                        nextState.Files.All(f=>f.After==Util.HashFile(Util.Under(sample,f.Path))),
                        "reinstalling the same package is a no-op");
                    var start=Util.Run(Util.Under(sample,@"ZML\ZMLModLoader.exe"),"--official --dry-run",Util.Under(sample,"ZML"),20);
                    Check(start.Contains("Official launch v1 ready."),"upgraded CLI correctly pinned to new launcher (dry run only)");
                    var archive=InstallEngine.CleanUninstall(sample);
                    Check(Util.HashFile(entry)==Util.Hash(source) && File.Exists(Util.Under(archive,@"mods\fixture-data\settings.ini")),
                        "upgraded installation uninstalls to signed original and keeps mod state in archive");
                } finally {
                    var full=Path.GetFullPath(sample);
                    if(Path.GetDirectoryName(full)!=Path.GetFullPath(area) || !Path.GetFileName(full).StartsWith("launcher-"))throw new IOException("fixture boundary");
                    Directory.Delete(full,true);
                }
            }
            foreach(var which in new[]{"Launcher.exe","Launcher.zml-original.exe"}) {
                foreach(var operation in new[]{"repair","uninstall","refresh"}) {
                    if(operation=="refresh" && which=="Launcher.exe")continue;
                    var sample=Fixture(fixture);
                    try {
                        game=InstallEngine.SuggestedGame(sample);
                        InstallEngine.Install(sample,game,files,false);
                        var entry=Util.Under(sample,"Launcher.exe");
                        var copy=Util.Under(sample,"Launcher.zml-original.exe");
                        var replace=Util.Under(sample,which);
                        Util.Atomic(replace,source);
                        var backup=Util.HashFile(Util.StatePath(sample));
                        if(operation=="repair") {
                            Util.Atomic(Util.Under(sample,page),clean);
                            Fails(()=>InstallEngine.Install(sample,game,files,false,1,true,true),"signed vendor migration supports rollback");
                            Check(backup==Util.HashFile(Util.StatePath(sample)) && Util.HashFile(replace)==Util.Hash(source),
                                  "failed migration preserves latest signed bytes and prior receipt");
                            InstallEngine.Install(sample,game,files,false,updateComponents:true);
                        } else if(operation=="refresh")InstallEngine.RefreshOfficial(Util.State(sample),BridgeProgram.WebAssets());
                        if(operation!="uninstall") {
                            var receipt=Util.State(sample);
                            Check(Util.HashFile(entry)==Util.Hash(files["ZMLLauncherBridge.exe"]) &&
                                Util.HashFile(copy)==Util.Hash(source) && receipt.Files.Single(f=>f.Path=="Launcher.exe").Before==Util.Hash(source),
                                "verified "+which+" update becomes the current restore baseline: "+operation);
                        }
                        InstallEngine.PreflightUninstall(sample);
                        InstallEngine.Uninstall(sample);
                        Check(Util.HashFile(entry)==Util.Hash(source) && !File.Exists(copy),"never downgrade official launcher: "+which+" "+operation);
                    } finally {
                        var full=Path.GetFullPath(sample);
                        if(Path.GetDirectoryName(full)!=Path.GetFullPath(area) || !Path.GetFileName(full).StartsWith("launcher-"))throw new IOException("fixture boundary");
                        Directory.Delete(full,true);
                    }
                }
            }
        }
    }
}
