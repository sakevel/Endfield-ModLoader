"""Full cold/warm CLI -> registered hidden bridge -> browser -> owned local child."""
import re
import shutil
import subprocess
import time
from pathlib import Path


def official_web(browser, source, folder, setup, passed):
    import psutil

    root = Path(folder)
    assert root.name.startswith("launcher-") and root.parent.name.startswith("fixtures-")
    assert (root / "fixture-only").is_file()
    exe = root / "ZML/ZMLModLoader.exe"
    game = root / "games/ZmlCliOnlyFixture.exe"
    url = (root / "1.6.0/res/web/index.html").as_uri()
    marker = root / "test.marker"
    raw_launcher = root / "Launcher.exe"
    native_exe = root / "1.6.0/Games.exe"
    shutil.copyfile(source, native_exe)
    clients = []
    errors = []

    def command(*args):
        proc = subprocess.Popen(
            [exe, *args], cwd=exe.parent, stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW,
        )
        clients.append(proc)
        return proc

    def check(proc, token, ok=False):
        data = proc.communicate(timeout=12)[0]
        assert (proc.returncode == 0) == ok and token in data, (proc.returncode, data[:450])
        return data

    def wait_for_file(path):
        deadline = time.monotonic() + 12
        while not path.exists() and time.monotonic() < deadline:
            assert not (root / "bridge.failed").exists(), "hidden bridge failed"
            time.sleep(.1)
        assert path.exists(), path

    def flush():
        page.wait_for_function("window.rounds>=window.minimum", timeout=10000)

    def rounds(count):
        page.evaluate("n=>{window.minimum=window.rounds+n}", count)
        flush()
        assert not hits and not marker.exists()

    page = browser.new_page(viewport={"width": 1280, "height": 800})
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    page.add_init_script("""(() => {
      const api=window.fetch;
      window.rounds=0;window.prepared=0;window.confirmed=0;
      window.fetch=async(url,opt)=>{
        const response=await api(url,opt);
        if(String(url).endsWith('/cli-poll')) window.rounds++;
        if(String(url).endsWith('/prepare-launch'))window.prepared++;
        if(String(url).endsWith('/cli-commit'))window.confirmed++;
        return response;
      };
    })();""")
    active = native = None
    hits = []
    try:
        check(command("--official", "--dry-run"), b"Official launch v1 ready.", True)
        other = root / "games/ZmlOtherClientFixture.exe"
        shutil.copyfile(game, other)
        check(command("--official", "--game", other), b"ZML_OFFICIAL_REPAIR")
        check(command("--official", "--", "--unexpected"), b"official launcher owns")
        entry = raw_launcher.read_bytes()
        raw_launcher.write_bytes(entry + b"x")
        try:
            check(command("--official", "--dry-run"), b"ZML_OFFICIAL_REPAIR")
        finally:
            raw_launcher.write_bytes(entry)
        assert not (root / "bridge.started").exists()
        passed.append("CLI preflight is side-effect free; foreign paths, unregistered bridge and game arguments refused")
        native = subprocess.Popen([native_exe, game, marker, game],
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  text=True, creationflags=subprocess.CREATE_NO_WINDOW)
        # Ordinary --game (no explicit --official) must select the registered flow.
        initial = command("--game", game)
        wait_for_file(root / "bridge.started")
        active = psutil.Process(int((root / "bridge.started").read_text()))
        assert Path(active.exe()) == raw_launcher
        check(command("--official"), b"ZML_OFFICIAL_BUSY")
        page.goto(url)
        page.evaluate(setup)

        def on_click():
            native.stdin.write("v\n")
            native.stdin.flush()
            _, pid, ok, _ = native.stdout.readline().split()
            assert ok == "1"
            hits.append(int(pid))

        page.expose_function("originalHandler", on_click)
        page.evaluate("""() => {
          document.querySelector('.fixture-main').onclick=()=>window.originalHandler();
          document.documentElement.className='theme_arknights';
        }""")
        rounds(2)
        page.evaluate("""() => {
          document.documentElement.className='theme_endfield';
          document.querySelector('.clamp-text-2').textContent='更新游戏';
        }""")
        rounds(2)
        page.evaluate("document.querySelector('.clamp-text-2').textContent='登录'")
        rounds(2)
        page.evaluate("""() => {
          document.querySelector('.clamp-text-2').textContent='开始游戏';
          document.querySelector('.fixture-main').setAttribute('aria-disabled','true');
        }""")
        rounds(2)
        page.evaluate("""() => {
          document.querySelector('.fixture-main').removeAttribute('aria-disabled');
          let cover=document.createElement('div');cover.id='modal';
          cover.style.cssText='position:fixed;inset:0;z-index:2147483646';
          document.body.appendChild(cover);
        }""")
        rounds(2)
        assert page.evaluate("prepared===0 && confirmed===0")
        passed.append("no launch for another game, updater, sign-in, disabled button, or modal overlay; concurrent request rejected")
        toggle = page.locator("#zml-launch-option input")
        assert not toggle.is_checked()
        setting = page.evaluate("localStorage.getItem('zml.loadMods.v1')")
        page.evaluate("document.getElementById('modal').remove()")
        for order in range(2):
            proc = initial if order == 0 else command("--official")
            page.wait_for_function("n=>confirmed===n && !document.querySelector('#zml-launch-option input').disabled",
                                   arg=order+1, timeout=30000)
            line = check(proc, b"Official runtime loaded into PID ", True)
            assert len(hits) == order+1 and re.findall(rb"Official runtime loaded into PID (\d+)\.", line) == [
                str(hits[-1]).encode()
            ]
            assert page.evaluate("prepared===confirmed")
            assert not toggle.is_checked() and page.evaluate("localStorage.getItem('zml.loadMods.v1')") == setting
            assert marker.read_text().startswith("native_started ")
            wait_for_file(Path(str(marker) + ".child"))
            assert Path(str(marker) + ".child").read_text() == "runtime_loaded"
            assert Path(active.exe()) == raw_launcher
            try:
                psutil.Process(hits[-1]).wait(timeout=10)
            except psutil.NoSuchProcess:
                pass
            Path(str(marker) + ".child").unlink()
        assert not errors, errors
        passed.append("real CLI cold start and warm reuse, one original handler per launch, verified child PID/runtime, checkbox preference preserved")
        # A disconnected client must not cause a delayed click after a login.
        page.evaluate("document.querySelector('.clamp-text-2').textContent='登录'")
        abandoned = command("--official")
        page.evaluate("window.minimum=window.rounds+2")
        flush()
        assert abandoned.poll() is None
        abandoned.terminate()
        abandoned.wait(timeout=5)
        page.evaluate("document.querySelector('.clamp-text-2').textContent='开始游戏'")
        # No further polling rounds should be needed while idle; allow more
        # than two server-side readiness samples to rule out a delayed click.
        page.wait_for_timeout(2600)
        assert len(hits) == 2 and page.evaluate("prepared===2")
        passed.append("cancelled CLI request cannot be replayed on a later ready page")
    finally:
        for cli in clients:
            if cli.poll() is None:
                cli.terminate()
                cli.wait(timeout=5)
        page.close()
        if native and native.poll() is None:
            native.stdin.write("q\n")
            native.stdin.flush()
            native.wait(timeout=5)
        (root / "bridge.stop").touch()
        if active:
            try:
                active.wait(timeout=5)
            except psutil.NoSuchProcess:
                pass
