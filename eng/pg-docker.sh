# Sourced by the PostgreSQL scripts (pg-sample-ci.sh, sql-benchmarks.sh): PostgreSQL in docker on a free local port
# with a random password (masked in GitHub Actions). The caller removes the container in its exit trap.
#
#   pg_docker_start <container> <image>      start it and wait until it is ready; sets PG_PORT and PG_PASSWORD
#   pg_docker_database <name> <schema.sql>   create a database from a schema file
#   pg_connection <name>                     print the database's connection string

pg_docker_start() {
  PG_CONTAINER="$1"
  PG_PASSWORD="$(openssl rand -hex 16)"
  if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::add-mask::$PG_PASSWORD"; fi
  echo "==> Starting PostgreSQL ($2)"
  POSTGRES_PASSWORD="$PG_PASSWORD" docker run -d --name "$PG_CONTAINER" -e POSTGRES_PASSWORD -p 127.0.0.1::5432 "$2" >/dev/null
  for _ in $(seq 1 60); do
    if docker exec "$PG_CONTAINER" pg_isready -U postgres >/dev/null 2>&1; then break; fi
    sleep 1
  done
  docker exec "$PG_CONTAINER" pg_isready -U postgres >/dev/null || { echo "FAIL: PostgreSQL did not start"; exit 1; }
  PG_PORT="$(docker port "$PG_CONTAINER" 5432/tcp | head -1 | sed 's/.*://')"
}

pg_docker_database() {
  docker exec "$PG_CONTAINER" psql -U postgres -qc "create database $1" >/dev/null
  docker exec -i "$PG_CONTAINER" psql -U postgres -d "$1" -q -v ON_ERROR_STOP=1 < "$2"
}

pg_connection() { printf 'Host=127.0.0.1;Port=%s;Username=postgres;Password=%s;Database=%s' "$PG_PORT" "$PG_PASSWORD" "$1"; }
