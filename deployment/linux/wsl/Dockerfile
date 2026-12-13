ARG BASE_IMAGE
FROM ${BASE_IMAGE}
ARG ENGINE_VERSION
ARG CLI_VERSION
ARG CONTAINERD_VERSION
ARG COMPOSE_VERSION
ENV DEBIAN_FRONTEND=noninteractive
# Dedicated seed build only; never start service daemons inside the build container.
RUN set -eu; . /etc/os-release; test "$ID:$VERSION_ID" = ubuntu:24.04; \
    printf '#!/bin/sh\nexit 101\n' > /usr/sbin/policy-rc.d; chmod 0755 /usr/sbin/policy-rc.d; \
    apt-get update; apt-get install -y --no-install-recommends --no-remove \
      ca-certificates curl gnupg systemd systemd-sysv dbus python3 rsync util-linux iproute2 passwd; \
    install -d -m 0755 /etc/apt/keyrings; \
    curl --proto '=https' --tlsv1.2 --fail --silent --show-error --max-time 60 \
      https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/marb-docker.asc; \
    test "$(gpg --batch --show-keys --with-colons /etc/apt/keyrings/marb-docker.asc | awk -F: '$1=="fpr" {print $10; exit}')" = 9DC858229FC7DD38854AE2D88D81803C0EBFCD88; \
    chmod 0644 /etc/apt/keyrings/marb-docker.asc; \
    printf 'deb [arch=amd64 signed-by=/etc/apt/keyrings/marb-docker.asc] https://download.docker.com/linux/ubuntu noble stable\n' > /etc/apt/sources.list.d/marb-docker.list; \
    apt-get update; apt-get install -y --no-install-recommends --no-remove \
      "docker-ce=$ENGINE_VERSION" "docker-ce-cli=$CLI_VERSION" \
      "containerd.io=$CONTAINERD_VERSION" "docker-compose-plugin=$COMPOSE_VERSION"; \
    for account in marb-photo marb-ml marb-media; do \
      useradd --system --user-group --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin "$account"; \
    done; \
    apt-get clean; rm -rf /var/lib/apt/lists/*; rm -f /usr/sbin/policy-rc.d; \
    truncate -s 0 /etc/machine-id; rm -f /var/lib/dbus/machine-id /var/lib/systemd/random-seed; ln -s /etc/machine-id /var/lib/dbus/machine-id
COPY package/ /opt/marb-host/
COPY units/ /etc/systemd/system/
COPY wsl.conf /etc/wsl.conf
RUN set -eu; chmod 0600 /opt/marb-host/wsl-seed.json; \
    chmod 0755 /opt/marb-host/host.py /opt/marb-host/wsl_prepare.py /opt/marb-host/services/*.sh; \
    dpkg-query -W -f='${Package}\t${Version}\n' | LC_ALL=C sort > /opt/marb-host/wsl-packages.tsv; \
    systemctl enable docker.service containerd.service; \
    test ! -e /etc/marb-linux; test ! -e /var/lib/marb-data
