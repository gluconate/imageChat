#!/usr/bin/python3
import base64
import fcntl
import io
import json
import os
import pathlib
import pwd
import re
import secrets
import shutil
import stat
import subprocess
import sys
import tempfile
import zipfile
import xml.etree.ElementTree as ET
import xml.parsers.expat

TOOLS = pathlib.Path('/opt/frame-tools')
MAX_SOURCE = 128 * 1024
MAX_ARCHIVE = 64 * 1024 * 1024
SIGNING_ROOT = pathlib.Path('/var/lib/frame-vm/.android-signing')


def private_path(path, directory=False):
    metadata = path.lstat()
    if metadata.st_uid != 0 or metadata.st_mode & 0o077 or not (stat.S_ISDIR(metadata.st_mode) if directory else stat.S_ISREG(metadata.st_mode)):
        raise ValueError('Signing storage permissions are invalid')


def save_signing_state(path, value):
    descriptor, temporary = tempfile.mkstemp(prefix='.state-', dir=path.parent)
    try:
        with os.fdopen(descriptor, 'w', encoding='utf-8') as output:
            json.dump(value, output)
            output.flush()
            os.fsync(output.fileno())
        os.replace(temporary, path)
        descriptor = os.open(path.parent, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(descriptor)
        finally:
            os.close(descriptor)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def prepare_android_signing(payload, unit):
    project_id = payload.get('projectId')
    expected = payload.get('expectedCertificate')
    minimum = payload.get('minimumVersion', 0)
    matched = re.fullmatch(r'frame-build-([a-f0-9]{32})-[123]\.service', unit)
    if not isinstance(project_id, str) or not re.fullmatch('[a-f0-9]{32}', project_id) or matched is None:
        raise ValueError('Invalid project signing identity')
    if type(minimum) is not int or not 0 <= minimum < 2100000000 or (expected is not None and (not isinstance(expected, str) or not re.fullmatch('[a-fA-F0-9]{64}', expected))):
        raise ValueError('Invalid signing continuity state')
    SIGNING_ROOT.mkdir(mode=0o700, exist_ok=True)
    private_path(SIGNING_ROOT, True)
    descriptor = os.open(SIGNING_ROOT / '.lock', os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
    with os.fdopen(descriptor, 'r+') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        directory = SIGNING_ROOT / project_id
        if not directory.exists():
            if expected is not None or minimum != 0:
                raise ValueError('Original project signing key is missing; restore its backup')
            with tempfile.TemporaryDirectory(prefix='.new-', dir=SIGNING_ROOT) as temporary:
                staging = pathlib.Path(temporary)
                password = secrets.token_urlsafe(32)
                password_path = staging / 'password'
                password_path.write_text(password, encoding='utf-8')
                password_path.chmod(0o600)
                environment = {'PATH': '/usr/bin:/bin', 'FRAME_STORE_PASSWORD': password}
                subprocess.run(['/usr/bin/keytool', '-genkeypair', '-noprompt', '-storetype', 'PKCS12', '-keystore', str(staging / 'project.p12'), '-alias', 'project', '-keyalg', 'RSA', '-keysize', '3072', '-validity', '10000', '-dname', 'CN=Frame Project ' + project_id, '-storepass:env', 'FRAME_STORE_PASSWORD', '-keypass:env', 'FRAME_STORE_PASSWORD'], env=environment, capture_output=True, check=True, timeout=60)
                (staging / 'project.p12').chmod(0o600)
                save_signing_state(staging / 'versions.json', {'next': 0, 'builds': {}})
                for name in ('project.p12', 'password', 'versions.json'):
                    with (staging / name).open('rb') as stream:
                        os.fsync(stream.fileno())
                os.rename(staging, directory)
        private_path(directory, True)
        for name in ('project.p12', 'password', 'versions.json'):
            private_path(directory / name)
        state = json.loads((directory / 'versions.json').read_text())
        if type(state.get('next')) is not int or not 0 <= state['next'] <= 2100000000 or not isinstance(state.get('builds'), dict):
            raise ValueError('Invalid signing version ledger')
        build_id = matched.group(1)
        if build_id in state['builds']:
            version = state['builds'][build_id]
            if type(version) is not int or not minimum < version <= state['next']:
                raise ValueError('Cannot reuse an already published version')
        else:
            version = max(state['next'], minimum) + 1
            if version > 2100000000:
                raise ValueError('Android version limit reached')
            state['next'] = version
            state['builds'][build_id] = version
            save_signing_state(directory / 'versions.json', state)
        return directory, version, expected


def sign_android_apk(unsigned, destination, signing, application_id):
    directory, version, expected = signing
    password = (directory / 'password').read_text(encoding='utf-8')
    environment = {'PATH': '/usr/bin:/bin', 'JAVA_HOME': '/usr/lib/jvm/java-17-openjdk-amd64', 'FRAME_STORE_PASSWORD': password}
    signer = str(TOOLS / 'android/build-tools/35.0.0/apksigner')
    subprocess.run([signer, 'sign', '--ks', str(directory / 'project.p12'), '--ks-key-alias', 'project', '--ks-pass', 'env:FRAME_STORE_PASSWORD', '--key-pass', 'env:FRAME_STORE_PASSWORD', '--v4-signing-enabled', 'false', '--out', str(destination), str(unsigned)], env=environment, capture_output=True, check=True, timeout=60)
    result = subprocess.run([signer, 'verify', '--verbose', '--print-certs', str(destination)], env={'PATH': '/usr/bin:/bin', 'JAVA_HOME': '/usr/lib/jvm/java-17-openjdk-amd64'}, capture_output=True, text=True, check=True, timeout=30)
    fingerprint = re.search(r'Signer #1 certificate SHA-256 digest: ([a-fA-F0-9]{64})', result.stdout)
    if fingerprint is None or (expected is not None and fingerprint.group(1).lower() != expected.lower()):
        raise ValueError('Project signing certificate changed; restore original key')
    return {'versionCode': version, 'certificateSha256': fingerprint.group(1).lower(), 'applicationId': application_id}


def safe_path(path, target):
    if not isinstance(path, str) or len(path) > 160 or not re.fullmatch(r'[A-Za-z0-9_./-]+', path):
        return False
    if any(not part or part.startswith('.') for part in path.split('/')):
        return False
    if target == 'web':
        return path == 'index.html' or (path.startswith(('src/', 'public/')) and pathlib.PurePosixPath(path).suffix in ('.js', '.css', '.html', '.json', '.svg'))
    if target == 'windows':
        return path == 'README.md' or (path.startswith('src/') and path.endswith('.cs')) or (path.startswith('assets/') and pathlib.PurePosixPath(path).suffix in ('.json', '.txt', '.csv', '.svg'))
    return path in ('android-app.json', 'app/src/main/AndroidManifest.xml', 'README.md', 'app/src/main/assets/xposed_init') or (path.startswith('app/src/main/java/com/frame/generated/') and path.endswith('.java')) or (path.startswith('app/src/main/res/') and path.endswith('.xml')) or (path.startswith('app/src/main/assets/') and pathlib.PurePosixPath(path).suffix in ('.txt', '.json', '.html', '.css', '.js', '.svg', '.sh'))


def android_identity(files):
    identity = {'applicationId': 'com.frame.generated', 'apkFileName': 'app-debug.apk', 'xposedApi': False}
    def unique_object(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                raise ValueError('Duplicate Android identity field')
            result[key] = value
        return result
    for item in files:
        if item['path'] == 'android-app.json':
            if len(item['content']) > 1024:
                raise ValueError('Android identity too large')
            data = json.loads(item['content'], object_pairs_hook=unique_object)
            if not isinstance(data, dict) or set(data) - set(identity):
                raise ValueError('Invalid Android identity fields')
            identity.update(data)
    application_id, apk_name = identity['applicationId'], identity['apkFileName']
    if not isinstance(identity['xposedApi'], bool):
        raise ValueError('xposedApi must be boolean')
    if not isinstance(application_id, str) or len(application_id) > 150 or not re.fullmatch(r'[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+', application_id):
        raise ValueError('Invalid Android application ID')
    if not isinstance(apk_name, str) or not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9_-]{0,63}\.apk', apk_name) or re.fullmatch(r'(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\.apk', apk_name, re.IGNORECASE):
        raise ValueError('Invalid APK filename')
    return identity


def validate_android_manifest(files, identity):
    manifest = next((item['content'] for item in files if item['path'] == 'app/src/main/AndroidManifest.xml'), None)
    if manifest is not None:
        def reject_entities(*args):
            raise ValueError('Manifest DTDs and external entities are not supported')
        parser = xml.parsers.expat.ParserCreate()
        parser.StartDoctypeDeclHandler = reject_entities
        parser.ExternalEntityRefHandler = reject_entities
        parser.Parse(manifest, True)
        root = ET.fromstring(manifest)
        if root.tag != 'manifest' or len(root.findall('application')) != 1:
            raise ValueError('Invalid Android manifest')
        if any('{http://schemas.android.com/apk/res/android}' + name in root.attrib for name in ('versionCode', 'versionCodeMajor', 'versionName')):
            raise ValueError('Android version attributes are framework-managed')
    if identity['xposedApi']:
        entry = next((item['content'] for item in files if item['path'] == 'app/src/main/assets/xposed_init'), '')
        if manifest is None or not entry.strip():
            raise ValueError('Xposed requires a custom manifest and xposed_init entries')


def run_build(payload, unit):
    target = payload.get('target')
    files = payload.get('files')
    if target not in ('web', 'android', 'windows') or not isinstance(files, list) or len(files) > 64:
        raise ValueError('Invalid target/files')
    builder = pwd.getpwnam('framebuild')
    pathlib.Path('/var/cache/frame-builds').mkdir(mode=0o700, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='build-', dir='/var/cache/frame-builds') as temporary:
        root = pathlib.Path(temporary)
        project, home, jail = root / 'project', root / 'home', root / 'jail'
        home.mkdir()
        jail.mkdir()
        if target == 'android':
            shutil.copytree(TOOLS / 'templates/android', project)
            shutil.copytree(TOOLS / 'gradle-cache', home / '.gradle')
            command = [str(TOOLS / 'gradle/bin/gradle'), '--offline', '--no-daemon', '--stacktrace', '--max-workers=1', '-Dorg.gradle.jvmargs=-Xmx1536m', ':app:assembleDebug']
        elif target == 'windows':
            shutil.copytree(TOOLS / 'templates/windows', project)
            command = [str(TOOLS / 'dotnet/dotnet'), 'publish', 'Software.csproj', '-c', 'Release', '--disable-build-servers', '-m:1', '-p:UseSharedCompilation=false', '-o', '/project/out']
        else:
            project.mkdir()
            command = ['/usr/bin/node', str(TOOLS / 'web/node_modules/vite/bin/vite.js'), 'build', '--base=./']
        total = 0
        paths = set()
        for item in files:
            path, content = item.get('path'), item.get('content')
            if not safe_path(path, target) or not isinstance(content, str) or path.lower() in paths:
                raise ValueError('Unsafe source')
            paths.add(path.lower())
            total += len(content.encode('utf-8'))
            if total > MAX_SOURCE:
                raise ValueError('Source limit')
            destination = project / path
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_text(content, encoding='utf-8')
        identity = android_identity(files) if target == 'android' else None
        signing = None
        if identity is not None:
            validate_android_manifest(files, identity)
            signing = prepare_android_signing(payload, unit)
            command.insert(-1, '-PframeVersionCode=' + str(signing[1]))
            (project / 'gradle.properties').write_text('frameVersionCode=' + str(signing[1]) + '\n', encoding='utf-8')
            (project / 'android-app.json').write_text(json.dumps(identity), encoding='utf-8')
            if identity['xposedApi']:
                (project / 'libs').mkdir(exist_ok=True)
                shutil.copyfile(TOOLS / 'xposed/api-82.jar', project / 'libs/xposed-api-82.jar')
        for folder in (project, home):
            for path in [folder] + list(folder.rglob('*')):
                if path.is_symlink():
                    raise ValueError('Unexpected symlink')
                os.chown(path, builder.pw_uid, builder.pw_gid)
        properties = [
            'User=framebuild', 'Group=framebuild', f'RootDirectory={jail}',
            'WorkingDirectory=/project', 'PrivateNetwork=yes', 'RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6',
            'PrivateTmp=yes', 'PrivateDevices=yes', 'ProtectSystem=strict', 'ProtectHome=tmpfs',
            'MountAPIVFS=yes', 'ProtectProc=invisible', 'ProcSubset=pid',
            'NoNewPrivileges=yes', 'CapabilityBoundingSet=', 'RestrictSUIDSGID=yes',
            'ProtectKernelTunables=yes', 'ProtectKernelModules=yes', 'ProtectControlGroups=yes',
            'RestrictNamespaces=yes', 'LockPersonality=yes', 'UMask=0077',
            'MemoryMax=3G', 'MemorySwapMax=0', 'TasksMax=256', 'CPUQuota=150%',
            'RuntimeMaxSec=300', 'TimeoutStopSec=10', 'KillMode=control-group',
            'LimitFSIZE=134217728', 'LimitNOFILE=1024',
            f'BindReadOnlyPaths=/usr /lib /lib64 /bin {TOOLS} /etc/alternatives /etc/java-17-openjdk /etc/passwd /etc/group',
            f'BindPaths={project}:/project {home}:/home/build',
            'ReadWritePaths=/project /home/build',
            'Environment=HOME=/home/build GRADLE_USER_HOME=/home/build/.gradle ANDROID_HOME=/opt/frame-tools/android JAVA_HOME=/usr/lib/jvm/java-17-openjdk-amd64 PATH=/usr/bin:/bin LANG=C.UTF-8 DOTNET_ROOT=/opt/frame-tools/dotnet DOTNET_CLI_HOME=/home/build DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NUGET_PACKAGES=/opt/frame-tools/windows-packages'
        ]
        invocation = ['/usr/bin/systemd-run', '--quiet', '--wait', '--pipe', '--collect', '--service-type=exec', '--unit=' + unit]
        for prop in properties:
            invocation.extend(['--property', prop])
        invocation.extend(command)
        with (root / 'build.log').open('wb') as log:
            try:
                result = subprocess.run(invocation, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT, env={'PATH': '/usr/bin:/bin'}, timeout=330)
            finally:
                subprocess.run(['/usr/bin/systemctl', 'stop', unit], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=20)
        with (root / 'build.log').open('rb') as log:
            log.seek(max(0, (root / 'build.log').stat().st_size - 6000))
            text = log.read(6000).decode('utf-8', errors='replace')
        if result.returncode != 0:
            return {'success': False, 'log': text, 'archive': None}
        output_bytes = 0
        output_count = 0
        for path in project.rglob('*'):
            mode = path.lstat().st_mode
            if not stat.S_ISREG(mode) and not stat.S_ISDIR(mode):
                raise ValueError('Nonregular output')
            output_count += 1
            output_bytes += path.lstat().st_size if stat.S_ISREG(mode) else 0
            if output_count > 10000 or output_bytes > 512 * 1024 * 1024:
                raise ValueError('Workspace output limit')
        output = project / (('app/build/outputs/apk/debug/' + identity['apkFileName']) if target == 'android' else {'web': 'dist/index.html', 'windows': 'out/Software.exe'}[target])
        if not output.is_file() or output.is_symlink():
            raise ValueError('Missing output')
        signing_info = None
        if signing is not None:
            signed = root / 'signed.apk'
            signing_info = sign_android_apk(output, signed, signing, identity['applicationId'])
            output = signed
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, 'w', zipfile.ZIP_DEFLATED) as archive:
            for item in files:
                archive.writestr('source/' + item['path'], item['content'])
            archive.writestr('build.log', text)
            if target == 'android':
                archive.write(output, identity['apkFileName'])
                archive.writestr('android-build.json', json.dumps(signing_info))
                archive.write(project / 'gradle.properties', 'source/gradle.properties')
                archive.writestr('source/SIGNING.txt', 'This APK was signed by the VM project signing key. Private signing material is not included.\nBuild future updates through the same VM project with the same applicationId.\nA source rebuild elsewhere uses a different debug key and cannot update this APK.\nBack up the VM data disk including protected .android-signing storage.\nAPKs generated before persistent signing was enabled may require a one-time uninstall.\n')
                if 'android-app.json' not in paths:
                    archive.write(project / 'android-app.json', 'source/android-app.json')
                for fixed in ('settings.gradle', 'build.gradle', 'app/build.gradle', 'app/src/main/AndroidManifest.xml'):
                    if fixed.lower() not in paths:
                        archive.write(project / fixed, 'source/' + fixed)
                if identity['xposedApi']:
                    archive.write(project / 'libs/xposed-api-82.jar', 'source/libs/xposed-api-82.jar')
                    archive.write(TOOLS / 'xposed/api-82.pom', 'source/libs/xposed-api-82.pom')
                    archive.write(TOOLS / 'xposed/APACHE-2.0.txt', 'source/libs/XPOSED-API-LICENSE.txt')
                for resource_file in (TOOLS / 'templates/android/app/src/main/res').rglob('*.xml'):
                    relative = resource_file.relative_to(TOOLS / 'templates/android').as_posix()
                    if relative.lower() not in paths:
                        archive.write(project / relative, 'source/' + relative)
            elif target == 'windows':
                for fixed in ('Software.csproj', 'NuGet.Config', 'app.manifest', 'BUILD.txt'):
                    archive.write(project / fixed, 'source/' + fixed)
                archive.write(project / 'BUILD.txt', 'BUILD.txt')
                for path in (project / 'out').rglob('*'):
                    if path.is_file():
                        archive.write(path, 'app/' + path.relative_to(project / 'out').as_posix())
            else:
                archive.writestr('source/package.json', json.dumps({'private': True, 'scripts': {'build': 'vite build --base=./'}, 'devDependencies': {'vite': '6.4.1'}}))
                for path in (project / 'dist').rglob('*'):
                    if path.is_symlink():
                        raise ValueError('Output symlink')
                    if path.is_file():
                        archive.write(path, 'site/' + str(path.relative_to(project / 'dist')))
        raw = buffer.getvalue()
        if len(raw) > (128 * 1024 * 1024 if target == 'windows' else MAX_ARCHIVE):
            raise ValueError('Artifact limit')
        return {'success': True, 'log': text, 'archive': base64.b64encode(raw).decode('ascii')}


def main():
    if os.geteuid() != 0 or len(sys.argv) != 4 or sys.argv[1] not in ('run', 'stop') or not re.fullmatch('[a-f0-9]{32}', sys.argv[2]) or sys.argv[3] not in ('1', '2', '3'):
        raise ValueError('Invalid invocation')
    unit = 'frame-build-' + sys.argv[2] + '-' + sys.argv[3] + '.service'
    if sys.argv[1] == 'stop':
        subprocess.run(['/usr/bin/systemctl', 'stop', unit], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=20)
        return
    try:
        raw = sys.stdin.buffer.read(MAX_SOURCE * 8 + 1)
        if len(raw) > MAX_SOURCE * 8:
            raise ValueError('Input limit')
        result = run_build(json.loads(raw), unit)
    except Exception as error:
        result = {'success': False, 'log': 'Native sandbox failed: ' + type(error).__name__, 'archive': None}
    print(json.dumps(result))


if __name__ == '__main__':
    main()