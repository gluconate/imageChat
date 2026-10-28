FROM node:22-bookworm-slim AS node
FROM gradle:8.11.1-jdk17
USER root
COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules /usr/local/lib/node_modules
RUN ln -s /usr/local/lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm && apt-get update && apt-get install -y --no-install-recommends python3 unzip curl ca-certificates && rm -rf /var/lib/apt/lists/*
ENV ANDROID_HOME=/opt/android GRADLE_USER_HOME=/opt/gradle-cache
RUN mkdir -p /opt/android/cmdline-tools && curl -fsSL https://dl.google.com/android/repository/commandlinetools-linux-11076708_latest.zip -o /tmp/tools.zip && unzip -q /tmp/tools.zip -d /opt/android/cmdline-tools && mv /opt/android/cmdline-tools/cmdline-tools /opt/android/cmdline-tools/latest && rm /tmp/tools.zip
RUN yes | /opt/android/cmdline-tools/latest/bin/sdkmanager --licenses >/dev/null; /opt/android/cmdline-tools/latest/bin/sdkmanager 'platforms;android-35' 'build-tools;35.0.0' 'platform-tools'
RUN mkdir /opt/web && cd /opt/web && npm install --save-exact vite@6.4.1 --no-audit --no-fund
COPY settings.gradle build.gradle /opt/templates/android/
COPY app.gradle /opt/templates/android/app/build.gradle
COPY AndroidManifest.xml /opt/templates/android/app/src/main/AndroidManifest.xml
COPY res/ /opt/templates/android/app/src/main/res/
RUN mkdir -p /opt/templates/android/app/src/main/java/com/frame/generated && printf 'package com.frame.generated; public class MainActivity extends android.app.Activity {}' > /opt/templates/android/app/src/main/java/com/frame/generated/MainActivity.java && cd /opt/templates/android && gradle --no-daemon --max-workers=1 -Dorg.gradle.jvmargs=-Xmx768m :app:assembleDebug && rm -rf app/build .gradle && chmod -R a+rX /opt/gradle-cache /opt/android
RUN useradd --uid 10001 --create-home builder
COPY run.py /opt/runner.py
ENTRYPOINT ["python3", "/opt/runner.py"]