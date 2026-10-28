#!/usr/bin/python3
import base64
import importlib.util
import io
import json
import os
import pathlib
import re
import shutil
import struct
import subprocess
import tempfile
import uuid
import xml.etree.ElementTree as ET
import zipfile


def fixture(target, branded=False):
    files = [{'path': 'index.html', 'content': '<!doctype html><title>VM build check</title><h1>Native website works</h1>'}]
    if target == 'windows':
        files = [
            {'path': 'src/Program.cs', 'content': 'using System; using System.Windows.Forms; namespace GeneratedSoftware; static class Program { [STAThread] static void Main() { ApplicationConfiguration.Initialize(); var window = new Form { Text = "VM Software Check", Width = 640, Height = 480 }; var button = new Button { Text = "Test action", Dock = DockStyle.Top }; button.Click += (_, _) => MessageBox.Show("Software check"); window.Controls.Add(button); Application.Run(window); } }'},
            {'path': 'assets/data.json', 'content': '{"fixture":true}'},
            {'path': 'README.md', 'content': '# Software check\nTrusted compilation fixture.\n'}
        ]
    if target == 'android':
        files = [{'path': 'app/src/main/java/com/frame/generated/MainActivity.java', 'content': 'package com.frame.generated; public class MainActivity extends android.app.Activity { public void onCreate(android.os.Bundle state) { super.onCreate(state); android.widget.TextView text = new android.widget.TextView(this); text.setText("Native VM build"); setContentView(text); } }'}]
        if branded:
            files.extend([
                {'path': 'android-app.json', 'content': '{"applicationId":"com.example.orbit","apkFileName":"Orbit-Notes.apk"}'},
                {'path': 'app/src/main/res/values/strings.xml', 'content': '<resources><string name="app_name">Orbit &amp; Notes</string></resources>'},
                {'path': 'app/src/main/res/drawable/ic_launcher_foreground.xml', 'content': '<vector xmlns:android="http://schemas.android.com/apk/res/android" android:width="108dp" android:height="108dp" android:viewportWidth="108" android:viewportHeight="108"><path android:fillColor="#D946EF" android:pathData="M54,24L84,54L54,84L24,54Z" /></vector>'}
            ])
    return {'target': target, 'files': files, 'projectId': uuid.uuid4().hex}


def check_result(result, expected):
    if not result['success']:
        raise RuntimeError(result['log'])
    with zipfile.ZipFile(io.BytesIO(base64.b64decode(result['archive']))) as archive:
        assert expected in archive.namelist()
    print(expected + ': PASS', flush=True)


def check_android(result, branded):
    expected_name = 'Orbit & Notes' if branded else 'Generated App'
    expected_id = 'com.example.orbit' if branded else 'com.frame.generated'
    apk_name = 'Orbit-Notes.apk' if branded else 'app-debug.apk'
    with zipfile.ZipFile(io.BytesIO(base64.b64decode(result['archive']))) as archive:
        names = archive.namelist()
        assert len(names) == len(set(names)), 'Duplicate source entries'
        identity = json.loads(archive.read('source/android-app.json'))
        assert identity['applicationId'] == expected_id and identity['apkFileName'] == apk_name
        assert apk_name in names
        manifest = ET.fromstring(archive.read('source/app/src/main/AndroidManifest.xml'))
        assert manifest.find('application/activity').get('{http://schemas.android.com/apk/res/android}name') == 'com.frame.generated.MainActivity'
        strings = ET.fromstring(archive.read('source/app/src/main/res/values/strings.xml'))
        assert strings.find("string[@name='app_name']").text == expected_name
        assert 'source/app/src/main/res/mipmap-anydpi-v26/ic_launcher.xml' in names
        assert 'source/app/src/main/res/drawable/ic_launcher_foreground.xml' in names
        with tempfile.TemporaryDirectory() as temporary:
            apk = pathlib.Path(temporary) / 'app.apk'
            apk.write_bytes(archive.read(apk_name))
            aapt = '/opt/frame-tools/android/build-tools/35.0.0/aapt2'
            badging = subprocess.run([aapt, 'dump', 'badging', str(apk)], capture_output=True, text=True, timeout=30, check=True).stdout
            assert "application-label:'" + expected_name + "'" in badging, badging
            assert "package: name='" + expected_id + "'" in badging, badging
            assert "launchable-activity: name='com.frame.generated.MainActivity'" in badging, badging
            assert 'application-icon-' in badging, 'Missing compiled launcher icon'
            with zipfile.ZipFile(apk) as packaged:
                foreground = next(name for name in packaged.namelist() if name.endswith('/ic_launcher_foreground.xml'))
            drawable = subprocess.run([aapt, 'dump', 'xmltree', str(apk), '--file', foreground], capture_output=True, text=True, timeout=30, check=True).stdout
            assert ('ffd946ef' if branded else 'ff0f766e') in drawable.lower(), drawable
    print(('Custom' if branded else 'Fallback') + ' APK package/filename/launcher/branding and complete source archive: PASS', flush=True)


def advanced_android_fixture(module):
    identity = {'applicationId': 'com.example.frameworkcheck', 'apkFileName': 'FrameworkCheck.apk', 'xposedApi': module}
    declarations = '<meta-data android:name="xposedmodule" android:value="true"/><meta-data android:name="xposedminversion" android:value="82"/><meta-data android:name="xposeddescription" android:value="Own-package compilation fixture"/>' if module else '<activity android:name="com.frame.generated.MainActivity" android:exported="true"><intent-filter><action android:name="android.intent.action.MAIN"/><category android:name="android.intent.category.LAUNCHER"/></intent-filter></activity><service android:name="com.frame.generated.LocalService" android:exported="false" android:foregroundServiceType="dataSync"/>'
    manifest = '<manifest xmlns:android="http://schemas.android.com/apk/res/android"><uses-permission android:name="android.permission.CAMERA"/><uses-permission android:name="android.permission.POST_NOTIFICATIONS"/><uses-permission android:name="android.permission.FOREGROUND_SERVICE"/><uses-permission android:name="android.permission.FOREGROUND_SERVICE_DATA_SYNC"/><application android:label="Flexible fixture" android:allowBackup="false">' + declarations + '</application></manifest>'
    files = [
        {'path': 'android-app.json', 'content': json.dumps(identity)},
        {'path': 'app/src/main/AndroidManifest.xml', 'content': manifest},
        {'path': 'README.md', 'content': 'Trusted compilation fixture. Requires user-granted Android permissions; module mode requires a compatible explicitly enabled framework. Not installed or executed by verification.'}
    ]
    if module:
        files.extend([
            {'path': 'app/src/main/assets/xposed_init', 'content': 'com.frame.generated.TestModule\n'},
            {'path': 'app/src/main/java/com/frame/generated/TestModule.java', 'content': 'package com.frame.generated; public class TestModule implements de.robv.android.xposed.IXposedHookLoadPackage { public void handleLoadPackage(de.robv.android.xposed.callbacks.XC_LoadPackage.LoadPackageParam context) throws Throwable { if (!"com.example.frameworkcheck".equals(context.packageName)) return; de.robv.android.xposed.XposedHelpers.findAndHookMethod("com.frame.generated.HookTarget", context.classLoader, "label", new de.robv.android.xposed.XC_MethodHook() { protected void afterHookedMethod(MethodHookParam parameter) { parameter.setResult("Fixture hook"); } }); } }'},
            {'path': 'app/src/main/java/com/frame/generated/HookTarget.java', 'content': 'package com.frame.generated; public class HookTarget { public String label() { return "Fixture target"; } }'}
        ])
    else:
        files.extend([
            {'path': 'app/src/main/java/com/frame/generated/MainActivity.java', 'content': 'package com.frame.generated; public class MainActivity extends android.app.Activity {}'},
            {'path': 'app/src/main/java/com/frame/generated/LocalService.java', 'content': 'package com.frame.generated; public class LocalService extends android.app.Service { public android.os.IBinder onBind(android.content.Intent intent) { return null; } }'},
            {'path': 'app/src/main/assets/notes.txt', 'content': 'Custom manifest fixture'}
        ])
    return {'target': 'android', 'files': files, 'projectId': uuid.uuid4().hex}


def check_advanced_android(result, module):
    check_result(result, 'FrameworkCheck.apk')
    with zipfile.ZipFile(io.BytesIO(base64.b64decode(result['archive']))) as archive:
        names = archive.namelist()
        assert len(names) == len(set(names)), 'Duplicate manifest/source entries'
        assert archive.read('source/app/src/main/AndroidManifest.xml').decode() == next(item['content'] for item in advanced_android_fixture(module)['files'] if item['path'].endswith('AndroidManifest.xml'))
        assert 'source/README.md' in names
        with tempfile.TemporaryDirectory() as temporary:
            apk = pathlib.Path(temporary) / 'fixture.apk'
            apk.write_bytes(archive.read('FrameworkCheck.apk'))
            aapt = '/opt/frame-tools/android/build-tools/35.0.0/aapt2'
            badging = subprocess.run([aapt, 'dump', 'badging', str(apk)], capture_output=True, text=True, timeout=30, check=True).stdout
            assert "package: name='com.example.frameworkcheck'" in badging
            assert 'android.permission.CAMERA' in badging and 'android.permission.POST_NOTIFICATIONS' in badging
            assert 'android.permission.INTERNET' not in badging, 'Default manifest was merged into custom source'
            tree = subprocess.run([aapt, 'dump', 'xmltree', str(apk), '--file', 'AndroidManifest.xml'], capture_output=True, text=True, timeout=30, check=True).stdout
            if module:
                assert 'launchable-activity:' not in badging, 'Headless module acquired a launcher'
                assert 'xposedmodule' in tree and 'xposedminversion' in tree
                assert 'source/libs/xposed-api-82.jar' in names and 'source/libs/XPOSED-API-LICENSE.txt' in names
                with zipfile.ZipFile(apk) as packaged:
                    assert packaged.read('assets/xposed_init').decode().strip() == 'com.frame.generated.TestModule'
                    assert not any(name.endswith('.jar') for name in packaged.namelist()), 'Compile-only API was packaged'
                    dex_file = pathlib.Path(temporary) / 'classes.dex'
                    dex_file.write_bytes(packaged.read('classes.dex'))
                dex = subprocess.run(['/opt/frame-tools/android/build-tools/35.0.0/dexdump', '-l', 'plain', str(dex_file)], capture_output=True, text=True, timeout=30, check=True)
                assert not re.search(r"Class descriptor\s*:\s*'Lde/robv/android/xposed/", dex.stdout), 'Xposed API class definitions were bundled'
            else:
                assert 'com.frame.generated.LocalService' in tree
                assert 'source/app/src/main/assets/notes.txt' in names
    print(('Headless Xposed API compile-only module' if module else 'Flexible permission/component manifest') + ': PASS', flush=True)


def check_windows(result):
    with zipfile.ZipFile(io.BytesIO(base64.b64decode(result['archive']))) as archive:
        names = archive.namelist()
        assert len(names) == len(set(names))
        for path in ['source/Software.csproj', 'source/NuGet.Config', 'source/app.manifest', 'source/BUILD.txt', 'source/src/Program.cs', 'source/README.md', 'app/assets/data.json', 'BUILD.txt']:
            assert path in names, path
        executable = archive.getinfo('app/Software.exe')
        assert executable.file_size > 10 * 1024 * 1024, 'Expected a bundled runtime'
        with archive.open(executable) as binary:
            header = binary.read(4096)
        assert header[:2] == b'MZ'
        offset = struct.unpack_from('<I', header, 0x3c)[0]
        assert header[offset:offset + 4] == b'PE\x00\x00'
        assert struct.unpack_from('<H', header, offset + 4)[0] == 0x8664, 'Expected x64 executable'
        assert struct.unpack_from('<H', header, offset + 24 + 68)[0] == 2, 'Expected Windows GUI subsystem'
    print('Windows x64 GUI executable, bundled runtime, assets and complete source archive: PASS', flush=True)


def check_signing(result, payload, previous=None):
    identity = next((json.loads(item['content']) for item in payload['files'] if item['path'] == 'android-app.json'), {})
    apk_name = identity.get('apkFileName', 'app-debug.apk')
    with zipfile.ZipFile(io.BytesIO(base64.b64decode(result['archive']))) as archive:
        info = json.loads(archive.read('android-build.json'))
        assert 'source/SIGNING.txt' in archive.namelist()
        assert archive.read('source/gradle.properties').decode().strip() == 'frameVersionCode=' + str(info['versionCode'])
        assert not any(name.endswith(('.p12', '.jks', '.keystore')) or name.endswith('/password') for name in archive.namelist())
        password = (pathlib.Path('/var/lib/frame-vm/.android-signing') / payload['projectId'] / 'password').read_bytes()
        assert all(password not in archive.read(entry) for entry in archive.namelist()), 'Private signing material leaked'
        with tempfile.TemporaryDirectory() as temporary:
            apk = pathlib.Path(temporary) / 'app.apk'
            apk.write_bytes(archive.read(apk_name))
            tools = pathlib.Path('/opt/frame-tools/android/build-tools/35.0.0')
            verified = subprocess.run([str(tools / 'apksigner'), 'verify', '--verbose', '--print-certs', str(apk)], capture_output=True, text=True, check=True, timeout=30).stdout
            assert info['certificateSha256'] in verified.lower()
            badging = subprocess.run([str(tools / 'aapt2'), 'dump', 'badging', str(apk)], capture_output=True, text=True, check=True, timeout=30).stdout
            assert "versionCode='" + str(info['versionCode']) + "'" in badging
            assert "package: name='" + info['applicationId'] + "'" in badging
    if previous:
        assert info['certificateSha256'] == previous['certificateSha256']
        assert info['versionCode'] > previous['versionCode']
        assert info['applicationId'] == previous['applicationId']
    print('Verified project signature/version and no signing material in downloads: PASS', flush=True)
    return info


def main():
    assert os.geteuid() == 0, 'Run with sudo on the VM.'
    spec = importlib.util.spec_from_file_location('runner', '/opt/frame-vm/ops/build.py')
    runner = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(runner)
    for invalid in ['{"applicationId":"com.bad;exec"}', '{"applicationId":null}', '{"apkFileName":"../escape.apk"}', '{"apkFileName":"CON.apk"}', '{"permissions":["camera"]}', '{"xposedApi":"true"}', '{"applicationId":"com.example.one","applicationId":"com.example.two"}']:
        try:
            runner.android_identity([{'path': 'android-app.json', 'content': invalid}])
        except ValueError:
            pass
        else:
            raise AssertionError('Unsafe Android identity accepted')
    print('Android identity rejects unsafe paths, IDs and unknown/duplicate fields: PASS', flush=True)
    try:
        runner.validate_android_manifest([{'path': 'app/src/main/AndroidManifest.xml', 'content': '<!DOCTYPE manifest [<!ENTITY file SYSTEM "file:///etc/passwd">]><manifest><application>&file;</application></manifest>'}], {'xposedApi': False})
    except ValueError:
        pass
    else:
        raise AssertionError('Manifest external entity was accepted')
    original = subprocess.run
    probe = '''import os,pathlib,socket
assert os.geteuid() != 0
assert os.environ.get('GRADLE_USER_HOME') == '/home/build/.gradle'
pathlib.Path('/home/build/probe').write_text('home writable')
pathlib.Path('/tmp/probe').write_text('temp writable')
for path in ['/var/lib/frame-vm', '/etc/frame-vm', '/opt/frame-vm', '/proc/1/root/var/lib/frame-vm']:
    assert not os.access(path, os.R_OK), path
assert 'IMAGECHAT_KEYVAULT_SECRET_URI' not in os.environ
assert 'FRAME_STORE_PASSWORD' not in os.environ
assert not os.access('/var/lib/frame-vm/.android-signing', os.R_OK)
for address in ['169.254.169.254', '1.1.1.1']:
    try:
        connection = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        connection.settimeout(2)
        assert connection.connect_ex((address, 80)) != 0
        connection.close()
    except OSError:
        pass
try:
    pathlib.Path('/opt/frame-tools/probe').write_text('unexpected')
    raise AssertionError('Toolchain was writable')
except OSError:
    pass
status = pathlib.Path('/proc/self/status').read_text()
assert 'NoNewPrivs:\\t1' in status
assert 'CapEff:\\t0000000000000000' in status
pathlib.Path('/project/dist').mkdir()
pathlib.Path('/project/dist/index.html').write_text('isolation passed')
'''
    def checked_run(arguments, **kwargs):
        if arguments[0] == '/usr/bin/systemd-run':
            arguments = arguments[:arguments.index('/usr/bin/node')] + ['/usr/bin/python3', '-c', probe]
        return original(arguments, **kwargs)
    runner.subprocess.run = checked_run
    check_result(runner.run_build(fixture('web'), 'frame-build-' + uuid.uuid4().hex + '-1.service'), 'site/index.html')
    print('Filesystem, read-only tools, unprivileged process, metadata and internet isolation: PASS')
    cancellation_id = uuid.uuid4().hex
    def cancelled_run(arguments, **kwargs):
        if arguments[0] != '/usr/bin/systemd-run':
            return original(arguments, **kwargs)
        arguments = arguments[:arguments.index('/usr/bin/node')] + ['/usr/bin/python3', '-c', 'import signal; print("ready", flush=True); signal.pause()']
        process = subprocess.Popen(arguments, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        try:
            assert process.stdout.readline().strip() == 'ready'
            original(['sudo', '-u', 'frameportal', 'sudo', '-n', '/opt/frame-vm/ops/build.py', 'stop', cancellation_id, '1'], timeout=20, check=True)
            process.communicate(timeout=20)
            return subprocess.CompletedProcess(arguments, process.returncode)
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=10)
    runner.subprocess.run = cancelled_run
    try:
        result = runner.run_build(fixture('web'), 'frame-build-' + cancellation_id + '-1.service')
    except ValueError as error:
        assert str(error) == 'Missing output'
        result = {'success': False, 'archive': None}
    assert not result['success'] and result['archive'] is None
    print('Cancellation stops the build unit without publishing artifacts: PASS')
    runner.subprocess.run = original
    invocation = ['systemd-run', '--quiet', '--wait', '--pipe', '--collect', '--service-type=exec', '--unit=frame-portal-check-' + uuid.uuid4().hex]
    for prop in ['User=frameportal', 'Group=frameportal', 'PrivateTmp=true', 'ProtectSystem=strict', 'ProtectHome=true', 'ReadWritePaths=/var/lib/frame-vm /var/cache/frame-builds']:
        invocation.extend(['--property', prop])
    invocation.extend(['/usr/bin/sudo', '-n', '/opt/frame-vm/ops/build.py', 'run', uuid.uuid4().hex, '1'])
    service_payload = fixture('android')
    process = original(invocation, input=json.dumps(service_payload), capture_output=True, text=True, timeout=400)
    assert process.returncode == 0, process.stderr[-6000:]
    check_result(json.loads(process.stdout), 'app-debug.apk')
    service_signing = check_signing(json.loads(process.stdout), service_payload)
    certificates = {service_signing['certificateSha256']}
    shutil.rmtree(runner.SIGNING_ROOT / service_payload['projectId'])
    print('Build and signing helper under the portal service restrictions: PASS')
    for target, expected, branded in [('web', 'site/index.html', False), ('android', 'app-debug.apk', False), ('android', 'Orbit-Notes.apk', True), ('windows', 'app/Software.exe', False)]:
        payload = fixture(target, branded)
        build_id = uuid.uuid4().hex
        process = subprocess.run(['sudo', '-u', 'frameportal', 'sudo', '-n', '/opt/frame-vm/ops/build.py', 'run', build_id, '1'], input=json.dumps(payload), capture_output=True, text=True, timeout=400)
        if process.returncode:
            raise RuntimeError(process.stderr[-6000:])
        result = json.loads(process.stdout)
        check_result(result, expected)
        if target == 'android':
            check_android(result, branded)
            signing = check_signing(result, payload)
            assert signing['certificateSha256'] not in certificates, 'Different projects reused a signing key'
            certificates.add(signing['certificateSha256'])
            retry = runner.prepare_android_signing(payload, 'frame-build-' + build_id + '-2.service')
            assert retry[1] == signing['versionCode'], 'Repair attempt changed version code'
            if branded:
                payload['expectedCertificate'] = signing['certificateSha256']
                payload['minimumVersion'] = signing['versionCode']
                process = subprocess.run(['sudo', '-u', 'frameportal', 'sudo', '-n', '/opt/frame-vm/ops/build.py', 'run', uuid.uuid4().hex, '1'], input=json.dumps(payload), capture_output=True, text=True, timeout=400, check=True)
                updated = json.loads(process.stdout)
                check_result(updated, expected)
                check_signing(updated, payload, signing)
            shutil.rmtree(runner.SIGNING_ROOT / payload['projectId'])
        if target == 'windows':
            check_windows(result)
    for module in (False, True):
        payload = advanced_android_fixture(module)
        process = subprocess.run(['sudo', '-u', 'frameportal', 'sudo', '-n', '/opt/frame-vm/ops/build.py', 'run', uuid.uuid4().hex, '1'], input=json.dumps(payload), capture_output=True, text=True, timeout=400)
        assert process.returncode == 0, process.stderr[-6000:]
        check_advanced_android(json.loads(process.stdout), module)
        check_signing(json.loads(process.stdout), payload)
        shutil.rmtree(runner.SIGNING_ROOT / payload['projectId'])


if __name__ == '__main__':
    main()