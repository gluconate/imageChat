import base64
import io
import json
import os
import pathlib
import re
import resource
import shutil
import signal
import subprocess
import tempfile
import urllib.request
import zipfile

MAX_SOURCE = 128 * 1024
MAX_ARCHIVE = 64 * 1024 * 1024


def safe_path(value, target):
    if not isinstance(value, str) or len(value) > 160 or not re.fullmatch(r'[A-Za-z0-9_./-]+', value):
        raise ValueError('Invalid source path')
    if any(not part or part.startswith('.') for part in value.split('/')):
        raise ValueError('Unsafe source path')
    if target == 'web':
        return value == 'index.html' or (value.startswith(('src/', 'public/')) and pathlib.PurePosixPath(value).suffix in ('.js', '.css', '.html', '.json', '.svg'))
    return (value.startswith('app/src/main/java/com/frame/generated/') and value.endswith('.java')) or (value.startswith('app/src/main/res/') and value.endswith('.xml'))


def restrict_child():
    os.setgroups([])
    os.setgid(10001)
    os.setuid(10001)
    resource.setrlimit(resource.RLIMIT_FSIZE, (128 * 1024 * 1024, 128 * 1024 * 1024))
    resource.setrlimit(resource.RLIMIT_NOFILE, (1024, 1024))
    os.umask(0o077)


def build(payload):
    target = payload.get('target')
    files = payload.get('files')
    if target not in ('web', 'android') or not isinstance(files, list) or len(files) > 64:
        raise ValueError('Invalid project')
    with tempfile.TemporaryDirectory(prefix='frame-build-') as temporary:
        root = pathlib.Path(temporary)
        project = root / 'project'
        home = root / 'home'
        home.mkdir()
        if target == 'android':
            shutil.copytree('/opt/templates/android', project)
            shutil.copytree('/opt/gradle-cache', home / '.gradle')
            command = ['/opt/gradle/bin/gradle', '--offline', '--no-daemon', '--max-workers=1', '-Dorg.gradle.jvmargs=-Xmx768m', ':app:assembleDebug']
        else:
            project.mkdir()
            command = ['/usr/local/bin/node', '/opt/web/node_modules/vite/bin/vite.js', 'build', '--base=./']
        total = 0
        paths = set()
        for item in files:
            path, content = item.get('path'), item.get('content')
            if not safe_path(path, target) or not isinstance(content, str) or path.lower() in paths:
                raise ValueError('Invalid generated source')
            paths.add(path.lower())
            total += len(content.encode('utf-8'))
            if total > MAX_SOURCE:
                raise ValueError('Source too large')
            destination = project / path
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_text(content, encoding='utf-8')
        for path in [root] + list(root.rglob('*')):
            os.chown(path, 10001, 10001)
        environment = {'PATH': '/usr/local/bin:/usr/bin:/bin', 'HOME': str(home), 'JAVA_HOME': os.environ['JAVA_HOME'],
                       'ANDROID_HOME': '/opt/android', 'GRADLE_USER_HOME': str(home / '.gradle'), 'LANG': 'C.UTF-8'}
        log_path = root / 'build.log'
        with log_path.open('wb') as log:
            process = subprocess.Popen(command, cwd=project, env=environment, stdout=log, stderr=subprocess.STDOUT,
                                       preexec_fn=restrict_child, start_new_session=True)
            try:
                code = process.wait(timeout=300)
            except subprocess.TimeoutExpired:
                os.killpg(process.pid, signal.SIGKILL)
                process.wait()
                return {'success': False, 'log': 'Build exceeded five minutes.', 'archive': None}
        with log_path.open('rb') as log:
            log.seek(max(0, log_path.stat().st_size - 6000))
            text = log.read(6000).decode('utf-8', errors='replace')
        if code != 0:
            return {'success': False, 'log': text, 'archive': None}
        output = project / ('dist/index.html' if target == 'web' else 'app/build/outputs/apk/debug/app-debug.apk')
        if not output.is_file():
            return {'success': False, 'log': 'Required build output was not produced.', 'archive': None}
        archive_buffer = io.BytesIO()
        with zipfile.ZipFile(archive_buffer, 'w', zipfile.ZIP_DEFLATED) as archive:
            for item in files:
                archive.writestr('source/' + item['path'], item['content'])
            if target == 'android':
                archive.write(output, 'app-debug.apk')
                for fixed in ('settings.gradle', 'build.gradle', 'app/build.gradle', 'app/src/main/AndroidManifest.xml'):
                    archive.write(project / fixed, 'source/' + fixed)
                for resource_file in pathlib.Path('/opt/templates/android/app/src/main/res').rglob('*.xml'):
                    relative = resource_file.relative_to('/opt/templates/android').as_posix()
                    if relative.lower() not in paths:
                        archive.write(project / relative, 'source/' + relative)
                archive.writestr('source/README.txt', 'Build with JDK 17, Gradle 8.11.1, Android SDK 35: gradle :app:assembleDebug\nDebug APK only; not signed for app-store distribution.\n')
            else:
                archive.writestr('source/package.json', json.dumps({'private': True, 'scripts': {'build': 'vite build --base=./', 'dev': 'vite'}, 'devDependencies': {'vite': '6.4.1'}}))
                for asset in (project / 'dist').rglob('*'):
                    if asset.is_symlink():
                        raise ValueError('Artifact symlink rejected')
                    if asset.is_file():
                        archive.write(asset, 'site/' + str(asset.relative_to(project / 'dist')))
            archive.writestr('build.log', text)
        raw = archive_buffer.getvalue()
        if len(raw) > MAX_ARCHIVE:
            raise ValueError('Artifact too large')
        return {'success': True, 'log': text, 'archive': base64.b64encode(raw).decode('ascii')}


def main():
    input_url = os.environ.pop('BUILD_INPUT')
    output_url = os.environ.pop('BUILD_OUTPUT')
    for value in (input_url, output_url):
        if not value.startswith('https://') or '.blob.core.windows.net/' not in value:
            raise ValueError('Only Azure blob transfer URLs are allowed')
    try:
        with urllib.request.urlopen(input_url, timeout=30) as response:
            data = response.read(MAX_SOURCE * 4 + 1)
        if len(data) > MAX_SOURCE * 4:
            raise ValueError('Input too large')
        result = build(json.loads(data))
    except Exception as error:
        result = {'success': False, 'log': 'Sandbox failure: ' + type(error).__name__, 'archive': None}
    request = urllib.request.Request(output_url, data=json.dumps(result).encode('utf-8'), method='PUT',
                                     headers={'x-ms-blob-type': 'BlockBlob', 'Content-Type': 'application/json'})
    with urllib.request.urlopen(request, timeout=60) as response:
        if response.status not in (200, 201):
            raise RuntimeError('Artifact transfer failed')
    print('Build result transferred.')


if __name__ == '__main__':
    main()