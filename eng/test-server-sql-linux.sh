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
mysql_pid=''
cleanup() {
  if [[ -n $mysql_pid ]]; then
    kill -TERM "$mysql_pid" 2>/dev/null || true
    wait "$mysql_pid" || true
  fi
  if [[ -f $root/pg/postmaster.pid ]]; then
    "$pg/pg_ctl" -D "$root/pg" -m fast -w stop
  fi
}
trap cleanup EXIT
"$pg/initdb" -D "$root/pg" --username=sharpite --auth-local=trust --auth-host=reject --encoding=UTF8 --no-locale
"$pg/pg_ctl" -D "$root/pg" -l "$root/pg.log" -o "-h '' -k '$root' -c unix_socket_permissions=0700" -w start
"$pg/createdb" -h "$root" -U sharpite "$db"

# The parent directory is mode 0700. Disable TCP, X protocol and file imports.
mysqld=(/usr/sbin/mysqld --no-defaults --basedir=/usr --datadir="$root/mysql" --socket="$root/mysql.sock"
  --pid-file="$root/mysql.pid" --skip-networking --mysqlx=OFF --secure-file-priv=NULL --log-error="$root/mysql.log")
"${mysqld[@]}" --initialize-insecure
"${mysqld[@]}" &
mysql_pid=$!
mysql=(mysql --no-defaults --protocol=SOCKET --socket="$root/mysql.sock" --user=root --connect-timeout=2)
for i in {1..60}; do
  if "${mysql[@]}" -e 'SELECT 1' > /dev/null 2>&1; then break; fi
  kill -0 "$mysql_pid" || { echo 'Temporary MySQL server stopped.' >&2; exit 1; }
  sleep 1
done
"${mysql[@]}" <<EOF
CREATE DATABASE \`$mysql_db\`;
CREATE USER 'sharpite'@'localhost';
GRANT SELECT, INSERT, UPDATE, CREATE, ALTER, INDEX ON \`$mysql_db\`.* TO 'sharpite'@'localhost';
EOF
export SHARPITE_POSTGRES_CONNECTION="Host=$root;Username=sharpite;Database=$db;Pooling=false"
export SHARPITE_MYSQL_CONNECTION="Server=$root/mysql.sock;Protocol=UnixSocket;User ID=sharpite;Database=$mysql_db;Pooling=false"
pwsh -NoProfile -File eng/test-server-sql.ps1
