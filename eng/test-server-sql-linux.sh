#!/bin/bash
# Provision two new, socket-only databases under the disposable runner's temp directory.
set -euo pipefail
if [[ ${GITHUB_ACTIONS:-} != true || ${RUNNER_ENVIRONMENT:-} != github-hosted ||
      ${SHARPITE_CI_RUNNER:-} != github-hosted || ${RUNNER_OS:-} != Linux ||
      ${GITHUB_REPOSITORY:-} != ShadowNineX/Sharpite || ${GITHUB_REF:-} != refs/heads/codex/sharpite-parity ||
      ${GITHUB_EVENT_NAME:-} != push || $EUID = 0 ]]; then
  echo 'Run the SQL fixture only on a disposable Linux CI runner.' >&2
  exit 1
fi
umask 077
root=$(mktemp -d "${RUNNER_TEMP:?}/db.XXXXXXXX")
export SHARPITE_CI_SQL_ROOT="$root"
pg=/usr/lib/postgresql/16/bin
db=sharpite_ci_$(tr -d '-' < /proc/sys/kernel/random/uuid)
mysql_db=sharpite_ci_$(tr -d '-' < /proc/sys/kernel/random/uuid)
mysql_container=''
cleanup() {
  if [[ -n $mysql_container ]]; then
    docker stop --timeout 15 "$mysql_container" >/dev/null || true
  fi
  if [[ -f $root/pg/postmaster.pid ]]; then
    "$pg/pg_ctl" -D "$root/pg" -m fast -w stop
  fi
}
trap cleanup EXIT
"$pg/initdb" -D "$root/pg" --username=sharpite --auth-local=trust --auth-host=reject --encoding=UTF8 --no-locale
"$pg/pg_ctl" -D "$root/pg" -l "$root/pg.log" -o "-h '' -k '$root' -c unix_socket_permissions=0700" -w start
"$pg/createdb" -h "$root" -U sharpite "$db"

# Use the server's standard data directory without touching the runner's installed
# server or its security profile. Share just the private MySQL directory and socket.
mkdir "$root/mysql"
image=mysql:8.0.46@sha256:7dcddc01f13bab2f15cde676d44d01f61fc9f99fe7785e86196dfc07d358ae2b
mysql_container=$(docker run --detach --network none --user "$(id -u):$(id -g)" --cap-drop ALL \
  --security-opt no-new-privileges --mount "type=bind,src=$root/mysql,dst=/var/lib/mysql" \
  --entrypoint /bin/sh "$image" -ec 'mysqld "$@" --initialize-insecure && exec mysqld "$@"' mysqld \
  --no-defaults --datadir=/var/lib/mysql/data --socket=/var/lib/mysql/mysql.sock \
  --pid-file=/var/lib/mysql/mysql.pid --skip-networking --mysqlx=OFF --secure-file-priv=NULL \
  --log-error=/var/lib/mysql/mysql.log)
mysql=(mysql --no-defaults --protocol=SOCKET --socket="$root/mysql/mysql.sock" --user=root --connect-timeout=2)
for i in {1..60}; do
  if "${mysql[@]}" -e 'SELECT 1' > /dev/null 2>&1; then break; fi
  if [[ $(docker inspect --format '{{.State.Running}}' "$mysql_container") != true ]]; then
    echo 'Temporary MySQL server stopped.' >&2
    grep -F '[ERROR]' "$root/mysql/mysql.log" >&2 || true
    exit 1
  fi
  sleep 1
done
"${mysql[@]}" <<EOF
CREATE DATABASE \`$mysql_db\`;
CREATE USER 'sharpite'@'localhost';
GRANT SELECT, INSERT, UPDATE, CREATE, ALTER, INDEX ON \`$mysql_db\`.* TO 'sharpite'@'localhost';
EOF
export SHARPITE_POSTGRES_CONNECTION="Host=$root;Username=sharpite;Database=$db;Pooling=false"
export SHARPITE_MYSQL_CONNECTION="Server=$root/mysql/mysql.sock;Protocol=UnixSocket;User ID=sharpite;Database=$mysql_db;Pooling=false"
pwsh -NoProfile -File eng/test-server-sql.ps1
