using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace ZmlSetup {
    // One local request, one official Start gesture. The browser cannot enqueue
    // requests, supply paths, choose a PID, or declare that the runtime loaded.
    internal sealed class OfficialLaunch : IDisposable {
        const int Busy=1, NotReady=2, Repair=3, Failed=4;
        readonly object gate=new object();
        readonly InstallState state;
        readonly NativeLaunch native;
        volatile bool stopped;
        NamedPipeServerStream listening;
        sealed class Request {
            internal readonly Process Caller;
            internal readonly string Id=Guid.NewGuid().ToString("N");
            internal readonly Stopwatch Clock=Stopwatch.StartNew();
            internal readonly DateTime Started=DateTime.UtcNow;
            internal long ReadySince=-1, LastSample, Deadline=60000, LastStatus;
            internal string Ticket;
            internal bool Offered, Committed;
            internal int Result=-1, Pid;
            internal Request(Process owner) {Caller=owner;}
            internal bool Live {
                get {return Result<0 && Clock.ElapsedMilliseconds<Deadline && !Caller.HasExited;}
            }
        }
        Request current;
        int waiting;
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out int pid);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
        static extern int GetPrivateProfileString(string section,string key,string fallback,StringBuilder buffer,int count,string path);

        internal OfficialLaunch(InstallState installation,NativeLaunch adapter) {
            state=installation;native=adapter;
        }
        internal void Listen(Action ensureLauncher) {
            var access=new PipeSecurity();
            access.SetAccessRuleProtection(true,false);
            access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
                PipeAccessRights.FullControl,AccessControlType.Deny));
            access.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,
                PipeAccessRights.FullControl,AccessControlType.Allow));
            string name;
            using(var self=Process.GetCurrentProcess())name="ZML.Official.v1."+self.Id;
            Task.Run(()=> {
                while(!stopped) {
                    try {
                        using(var pipe=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous,256,256,access)) {
                            lock(gate) { if(stopped)return; listening=pipe; }
                            pipe.WaitForConnection();
                            lock(gate) { listening=null; if(stopped)return; }
                            Serve(pipe,ensureLauncher);
                        }
                    } catch(Exception) { if(!stopped)Thread.Sleep(250); }
                }
            });
        }
        bool Matches(int pid) {
            var actual=Util.ProcessImagePath(pid);
            var loader=Util.Under(state.Root,@"ZML\ZMLModLoader.exe");
            var ini=Util.Under(state.Root,@"ZML\loader.ini");
            if(!String.Equals(actual,loader,StringComparison.OrdinalIgnoreCase))return false;
            foreach(string path in new[]{@"ZML\ZMLModLoader.exe",@"ZML\loader.ini","Launcher.exe"}) {
                var item=state.Files.SingleOrDefault(f=>f.Path==path);
                if(item==null || Util.HashFile(Util.Under(state.Root,path))!=item.After)return false;
            }
            var game=new StringBuilder(32768);
            return GetPrivateProfileString("loader","game","",game,game.Capacity,ini)>0 &&
                String.Equals(game.ToString(),state.Game,StringComparison.OrdinalIgnoreCase);
        }
        void Serve(NamedPipeServerStream pipe,Action ensureLauncher) {
            int pid;
            if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid))return;
            using(var caller=Process.GetProcessById(pid))
            using(var self=Process.GetCurrentProcess()) {
                if(caller.SessionId!=self.SessionId || !Matches(pid)) {Reply(pipe,Repair,0);return;}
                var expected=Encoding.ASCII.GetBytes("ZML-OFFICIAL-1\n");
                var bytes=new byte[expected.Length];
                var read=pipe.BeginRead(bytes,0,bytes.Length,null,null);
                if(!read.AsyncWaitHandle.WaitOne(3000) || pipe.EndRead(read)!=bytes.Length ||
                    !bytes.SequenceEqual(expected) || caller.HasExited)return;
                if(ensureLauncher!=null)ensureLauncher();
                var request=new Request(caller);
                lock(gate) {
                    if(stopped || current!=null) {Reply(pipe,Busy,0);return;}
                    current=request;
                    Monitor.PulseAll(gate);
                }
                try {
                    Wait(request);
                    Reply(pipe,request.Result,request.Pid);
                    pipe.WaitForPipeDrain();
                } finally {
                    lock(gate) { if(current==request)current=null;Monitor.PulseAll(gate); }
                }
            }
        }
        static void Reply(Stream stream,int code,int pid) {
            var response=new byte[8];
            Buffer.BlockCopy(BitConverter.GetBytes(code),0,response,0,4);
            Buffer.BlockCopy(BitConverter.GetBytes(pid),0,response,4,4);
            stream.Write(response,0,response.Length);
        }
        void Wait(Request r) {
            for(;;) {
                string poll=null;
                lock(gate) {
                    if(r.Result>=0)return;
                    if(stopped || !r.Live) {
                        r.Result=r.Offered?Failed:NotReady;
                        break;
                    }
                    // A successful official launch can send Qt to the tray.
                    // Finish even if Chromium subsequently throttles its timers.
                    if(r.Committed && r.Clock.ElapsedMilliseconds-r.LastStatus>1200)poll=r.Ticket;
                    else Monitor.Wait(gate,250);
                }
                if(poll!=null) {
                    try { Status(poll,false); }
                    catch(Exception) { lock(gate) {if(r.Result<0)r.Result=Failed;} }
                }
            }
            if(r.Ticket!=null)try {native.Status(r.Ticket,true);} catch(Exception) {}
        }
        internal object Poll(bool ready) {
            lock(gate) {
                var r=current;
                if(stopped || waiting>=2)return new {ok=true};
                if(r==null || r.Offered || !r.Live) {
                    // Sleep on a native notification, not a background Chromium
                    // timer. Only two of the eight HTTP slots may wait here.
                    // Never use a readiness sample taken before a pending launch.
                    waiting++;
                    try {Monitor.Wait(gate,20000);} finally {waiting--;}
                    return new {ok=true,poll=true};
                }
                long now=r.Clock.ElapsedMilliseconds;
                if(!ready || now-r.LastSample>5000)r.ReadySince=-1;
                r.LastSample=now;
                if(ready && r.ReadySince<0)r.ReadySince=now;
                if(!ready || now-r.ReadySince<350) {
                    waiting++;
                    try {Monitor.Wait(gate,ready?500:900);} finally {waiting--;}
                    return new {ok=true,poll=true};
                }
                r.Offered=true;
                r.Deadline=now+85000;
                return new {ok=true,request=r.Id};
            }
        }
        internal object Decline(string id) {
            lock(gate) {
                var r=current;
                if(r==null || r.Id!=id || !r.Offered || r.Ticket!=null)throw new IOException("启动请求已失效。");
                r.Result=NotReady;Monitor.PulseAll(gate);
                return new {ok=true};
            }
        }
        internal object Prepare(string id) {
            Request r;
            lock(gate) {
                r=current;
                if(id==null) {
                    if(r!=null && r.Live)throw new IOException("已有命令行启动请求，请勿重复点击。");
                } else {
                    if(r==null || r.Id!=id || !r.Live || !r.Offered || r.Ticket!=null)
                        throw new IOException("启动请求已过期或已被处理。");
                    r.Ticket=""; // reserve before the potentially slow native preflight
                }
            }
            if(id==null)return native.Prepare();
            try {
                var prepared=native.Prepare();
                lock(gate) {
                    if(current==r && r.Live) {r.Ticket=prepared.ticket;return prepared;}
                }
                native.Status(prepared.ticket,true);
                throw new IOException("启动请求已结束。");
            } catch {
                lock(gate) {if(current==r) {r.Result=Failed;Monitor.PulseAll(gate);}}
                throw;
            }
        }
        internal object Commit(string ticket) {
            lock(gate) {
                var r=current;
                if(r==null || String.IsNullOrEmpty(ticket) || r.Ticket!=ticket || r.Committed || !r.Live)
                    throw new IOException("启动请求已取消，未点击。");
                r.Committed=true;r.LastStatus=r.Clock.ElapsedMilliseconds;
                return new {ok=true};
            }
        }
        int ConfirmedPid(Request r) {
            int id=0;
            foreach(var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(state.Game)))using(p) {
                if(!String.Equals(Util.ProcessImagePath(p.Id),state.Game,StringComparison.OrdinalIgnoreCase))continue;
                if(id!=0 || p.StartTime.ToUniversalTime()<r.Started || p.HasExited)return 0;
                id=p.Id;
            }
            return id;
        }
        internal object Status(string ticket,bool cancel) {
            try {
                var result=native.Status(ticket,cancel);
                lock(gate) {
                    var r=current;
                    if(r!=null && r.Ticket==ticket && r.Result<0) {
                        r.LastStatus=r.Clock.ElapsedMilliseconds;
                        if(result.state=="loaded" && !cancel && r.Committed && r.Live) {
                            r.Pid=ConfirmedPid(r);
                            r.Result=r.Pid==0?Failed:0;
                        } else if(cancel || result.state=="cancelled")r.Result=Failed;
                        Monitor.PulseAll(gate);
                    }
                }
                return result;
            } catch {
                lock(gate) {
                    if(current!=null && current.Ticket==ticket && current.Result<0) {
                        current.Result=Failed;Monitor.PulseAll(gate);
                    }
                }
                throw;
            }
        }
        public void Dispose() {
            lock(gate) {
                stopped=true;
                if(listening!=null)listening.Dispose();
                Monitor.PulseAll(gate);
            }
        }
    }
}
