#!/bin/bash
# 冒烟检查：先启动服务（dotnet run --urls http://127.0.0.1:5080），再运行 ./check.sh
B=http://127.0.0.1:5080
NO=$(date +%s)
fail=0
check() { [ "$1" = "$2" ] && echo "ok  $3" || { echo "FAIL $3: got [$1] want [$2]"; fail=1; }; }

# 幂等：两次相同支付返回同一单，流水只记一笔
r1=$(curl -s -X POST $B/pay -H "Content-Type: application/json" -d "{\"bizNo\":\"CHK-$NO\",\"type\":\"\u5145\u503c\",\"amount\":10,\"channel\":\"wechat\"}")
r2=$(curl -s -X POST $B/pay -H "Content-Type: application/json" -d "{\"bizNo\":\"CHK-$NO\",\"type\":\"\u5145\u503c\",\"amount\":10,\"channel\":\"wechat\"}")
check "$r1" "$r2" "重复支付幂等返回原单"

curl -s -X POST $B/refund/CHK-$NO > /dev/null
n=$(curl -s $B/ledger | grep -o "CHK-$NO-refund" | wc -l)
check "$n" "1" "退款记账一笔"

# 自动补偿：alipay 大额单 Failed → 对账标记待补偿 → 冲正重试至成功（轮间隔 10s，第 3 轮成功）
curl -s -X POST $B/pay -H "Content-Type: application/json" \
  -d "{\"bizNo\":\"CHK-C-$NO\",\"type\":0,\"amount\":20000,\"channel\":\"alipay\"}" > /dev/null
gone=""
for i in $(seq 1 9); do
  sleep 10
  curl -s $B/compensation | grep -q "CHK-C-$NO" || { gone=yes; break; }
done
check "$gone" "yes" "待补偿单自动冲正成功（约 30s）"

[ $fail -eq 0 ] && echo "ALL PASS" || exit 1
