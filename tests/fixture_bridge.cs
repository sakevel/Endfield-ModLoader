using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace ZmlSetup {
    // Hidden test entry; no vendor program is started. The real CLI opens this
    // via ShellExecute and the test browser drives the ordinary official DOM.
    static class FixtureBridge {
        [STAThread] public static int Main() {
            var root=AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            if(!Path.GetFileName(root).StartsWith("launcher-") ||
                !Path.GetFileName(Path.GetDirectoryName(root)).StartsWith("fixtures-") ||
                !File.Exists(Path.Combine(root,"fixture-only")))return 2;
            try {
                var state=Util.State(root);
                if(state.Game!=Util.Under(root,@"games\ZmlCliOnlyFixture.exe"))return 3;
                state=InstallEngine.RefreshOfficial(state,BridgeProgram.WebAssets());
                using(var server=new BridgeServer(state,true,Path.Combine(root,"local-index.json"),Path.Combine(root,"local-release.json"))) {
                    using(var self=Process.GetCurrentProcess())File.WriteAllText(Path.Combine(root,"bridge.started"),self.Id.ToString());
                    var watch=Stopwatch.StartNew();
                    while(watch.Elapsed.TotalMinutes<5 && !File.Exists(Path.Combine(root,"bridge.stop")))Thread.Sleep(200);
                }
                return 0;
            } catch(Exception e) {
                File.WriteAllText(Path.Combine(root,"bridge.failed"),e.GetType().Name);
                return 1;
            }
        }
    }
}
