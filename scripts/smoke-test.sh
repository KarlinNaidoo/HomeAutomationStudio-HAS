#!/usr/bin/env bash
# End-to-end check of the running Docker stack (start it with: docker compose --profile sim up -d).
# Exercises: discovery, control, live state, history in TimescaleDB, UI, and recovery from restarts.
set -euo pipefail
CORE=${CORE:-http://localhost:8080}
ANALYTICS=${ANALYTICS:-http://localhost:8090}
pass=0; fail=0
ok()   { echo "  PASS  $1"; pass=$((pass+1)); }
bad()  { echo "  FAIL  $1"; fail=$((fail+1)); }
json() { python3 -c "import json,sys; d=json.load(sys.stdin); print($1)"; }
until_true() { # until_true <seconds> <command...>
  local deadline=$((SECONDS+$1)); shift
  until "$@" >/dev/null 2>&1; do [ $SECONDS -ge $deadline ] && return 1; sleep 0.05; done
}
devices_count() { [ "$(curl -fs "$CORE/api/devices" | json 'len(d)')" = "$1" ]; }
state_is() { [ "$(curl -fs "$CORE/api/devices/$1" | json "d['state'].get('$2')")" = "$3" ]; }
cmd() { curl -fs -o /dev/null -X POST "$CORE/api/devices/$1/commands" -H 'Content-Type: application/json' -d "{\"capability\":\"$2\",\"value\":$3}"; }

echo "Home Automation Studio smoke test"
until_true 60 curl -fs "$CORE/api/health" && ok "core healthy" || bad "core healthy"
until_true 60 devices_count 6 && ok "6 simulated devices discovered" || bad "device discovery"
curl -fs "$CORE/" | grep -q "Home Automation Studio" && ok "web UI served" || bad "web UI served"

cmd mqtt:a0b1c2d3e4f5 led_strip:on_off true
until_true 5 state_is mqtt:a0b1c2d3e4f5 led_strip:on_off True && ok "ESPHome LED strip switched on" || bad "LED strip on"
cmd mqtt:a0b1c2d3e4f5 led_strip:color_rgb '"#ff6600"'
until_true 5 state_is mqtt:a0b1c2d3e4f5 led_strip:color_rgb '#ff6600' && ok "LED strip colour set" || bad "LED strip colour"
cmd tasmota:DC4F22A1B2C3 relay:on_off true
until_true 5 state_is tasmota:DC4F22A1B2C3 relay:on_off True && ok "Sonoff Basic relay on" || bad "Sonoff relay"
cmd tasmota:DC4F22D4E5F6 relay:on_off true
until_true 5 state_is tasmota:DC4F22D4E5F6 energy_power:measurement 60 && ok "Sonoff POW reports 60 W" || bad "POW energy"

start=$(date +%s%N); cmd tasmota:DC4F22A1B2C3 relay:on_off false
until_true 5 state_is tasmota:DC4F22A1B2C3 relay:on_off False
echo "        HTTP command -> device -> confirmed state: $(( ($(date +%s%N)-start)/1000000 )) ms (via curl, includes process start-up of curl and python)"

history_has_rows() { [ "$(curl -fs "$ANALYTICS/history/tasmota:DC4F22A1B2C3/relay:on_off?hours=1" | json 'len(d["points"])')" -ge 2 ]; }
until_true 15 history_has_rows && ok "state history stored in TimescaleDB" || bad "history in TimescaleDB"

docker compose restart mqtt >/dev/null 2>&1
until_true 30 cmd tasmota:DC4F22A1B2C3 relay:on_off true && until_true 10 state_is tasmota:DC4F22A1B2C3 relay:on_off True \
  && ok "recovers after MQTT broker restart" || bad "broker restart recovery"

docker compose restart core >/dev/null 2>&1
until_true 60 devices_count 6 && until_true 10 state_is tasmota:DC4F22A1B2C3 relay:on_off True \
  && ok "core restart: devices and state rebuilt from retained messages" || bad "core restart recovery"

docker compose restart nats >/dev/null 2>&1
cmd tasmota:DC4F22A1B2C3 relay:on_off false || true
sleep 3
cmd tasmota:DC4F22A1B2C3 relay:on_off true || true
last_is_on() { [ "$(curl -fs "$ANALYTICS/history/tasmota:DC4F22A1B2C3/relay:on_off?hours=1" | json 'd["points"][-1]["value"]')" = "1.0" ]; }
until_true 20 last_is_on && ok "analytics keeps recording after NATS restart" || bad "NATS restart recovery"

echo "$pass passed, $fail failed"
[ $fail -eq 0 ]
