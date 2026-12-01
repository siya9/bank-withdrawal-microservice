#!/usr/bin/env bash
# Local smoke test for the withdrawal API.
# Prereqs: DB seeded with db/local/seed.sql, app running (default http://localhost:5080).
# Usage:   bash tests/smoke-test.sh [base-url]
BASE=${1:-http://localhost:5080}
RUN=$(date +%s)            # makes idempotency keys unique per run
pass=0; fail=0

# check <name> <expected-status> <idempotency-key|-> <json-body>
check() {
  local name=$1 expected=$2 key=$3 body=$4 hdr=()
  [ "$key" != "-" ] && hdr=(-H "Idempotency-Key: $key")
  local out status
  out=$(curl -s -w '\n%{http_code}' -X POST "$BASE/api/bank/withdraw" \
        -H 'Content-Type: application/json' "${hdr[@]}" -d "$body")
  status=${out##*$'\n'}; LAST_BODY=${out%$'\n'*}
  if [ "$status" = "$expected" ]; then pass=$((pass+1)); r=PASS; else fail=$((fail+1)); r=FAIL; fi
  printf '%-4s %-45s expected %s got %s\n     %s\n' "$r" "$name" "$expected" "$status" "$LAST_BODY"
}

check "1. successful withdrawal (acct 1, R100.50)" 201 "ok-$RUN-0001" '{"accountId":1,"amount":100.50}'
WID=$(echo "$LAST_BODY" | grep -o '"withdrawalId":"[^"]*"' | cut -d'"' -f4)
check "2. retry same key + same body -> replay"     200 "ok-$RUN-0001" '{"accountId":1,"amount":100.50}'
check "3. same key, different amount -> conflict"   409 "ok-$RUN-0001" '{"accountId":1,"amount":999}'
check "4. insufficient funds (acct 2)"              422 "nf-$RUN-0001" '{"accountId":2,"amount":500}'
check "5. frozen account (acct 3)"                  422 "fz-$RUN-0001" '{"accountId":3,"amount":10}'
check "6. over per-transaction limit (acct 4)"      422 "pt-$RUN-0001" '{"accountId":4,"amount":50000.01}'
check "7a. daily limit: 50k #1 (acct 4)"            201 "dl-$RUN-0001" '{"accountId":4,"amount":50000}'
check "7b. daily limit: 50k #2 (acct 4)"            201 "dl-$RUN-0002" '{"accountId":4,"amount":50000}'
check "7c. daily limit: 0.01 more -> rejected"      422 "dl-$RUN-0003" '{"accountId":4,"amount":0.01}'
check "8. unknown account"                          404 "na-$RUN-0001" '{"accountId":999,"amount":10}'
check "9. negative amount"                          400 "va-$RUN-0001" '{"accountId":1,"amount":-5}'
check "10. three decimals"                          400 "va-$RUN-0002" '{"accountId":1,"amount":1.005}'
check "11. missing amount"                          400 "va-$RUN-0003" '{"accountId":1}'
check "12. missing Idempotency-Key header"          400 -              '{"accountId":1,"amount":10}'
check "13. key too short"                           400 "short"        '{"accountId":1,"amount":10}'
check "13b. malformed JSON body"                    400 "mj-$RUN-0001" '{"accountId":1,"amount":'
check "13c. unsafe characters in key"               400 "bad key <$RUN>" '{"accountId":1,"amount":10}'
check "13d. amount larger than DECIMAL(19,2)"       400 "big-$RUN-0001" '{"accountId":1,"amount":100000000000000000}'

# Wrong content type is refused before the body is read
code=$(curl -s -o /dev/null -w '%{http_code}' -X POST "$BASE/api/bank/withdraw" \
       -H 'Content-Type: text/plain' -H "Idempotency-Key: ct-$RUN-0001" -d 'accountId=1&amount=10')
[ "$code" = 415 ] && { pass=$((pass+1)); r=PASS; } || { fail=$((fail+1)); r=FAIL; }
printf '%-4s %-45s expected 415 got %s\n' "$r" "13e. non-JSON content type" "$code"

# Payment responses must not be cached
cc=$(curl -s -D - -o /dev/null -X POST "$BASE/api/bank/withdraw" -H 'Content-Type: application/json' \
     -H "Idempotency-Key: ok-$RUN-0001" -d '{"accountId":1,"amount":100.50}' | grep -i '^cache-control:' | tr -d '\r')
echo "$cc" | grep -qi 'no-store' && { pass=$((pass+1)); r=PASS; } || { fail=$((fail+1)); r=FAIL; }
printf '%-4s %-45s expected no-store got "%s"\n' "$r" "13f. Cache-Control on payment response" "$cc"

# Lookup endpoint
code=$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/bank/withdrawals/$WID")
[ "$code" = 200 ] && { pass=$((pass+1)); r=PASS; } || { fail=$((fail+1)); r=FAIL; }
printf '%-4s %-45s expected 200 got %s\n' "$r" "14. GET withdrawal by id" "$code"
code=$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/bank/withdrawals/00000000-0000-0000-0000-000000000000")
[ "$code" = 404 ] && { pass=$((pass+1)); r=PASS; } || { fail=$((fail+1)); r=FAIL; }
printf '%-4s %-45s expected 404 got %s\n' "$r" "15. GET unknown withdrawal" "$code"

echo; echo "passed: $pass  failed: $fail"
[ "$fail" -eq 0 ]
