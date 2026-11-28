#!/bin/sh
# Declares the one-way bridge through the brokers' management APIs. The same steps set up a real deployment.
#
# Both queues must exist before anything is published, or the broker drops the events:
#   cloud:   readers (topic) -> readers-api       (the service declares the same; the arguments must match)
#   on-prem: integration (topic) -> readers-bridge, which the shovel empties
# The shovel reads from a durable QUEUE. A shovel that reads from an exchange uses a temporary queue and loses the
# events published while the link is down.
set -eu

CLOUD="http://rabbitmq-cloud:15672/api"
ONPREM="http://rabbitmq-onprem:15672/api"

call() { # user:password method url json
  curl --fail-with-body --silent --show-error -u "$1" -H 'content-type: application/json' -X "$2" "$3" -d "$4"
}

C="readers:$CLOUD_PASSWORD"
call "$C" PUT "$CLOUD/exchanges/%2F/readers" '{"type":"topic","durable":true}'
call "$C" PUT "$CLOUD/exchanges/%2F/readers.dlx" '{"type":"direct","durable":true}'
call "$C" PUT "$CLOUD/queues/%2F/readers-api" \
  '{"durable":true,"arguments":{"x-dead-letter-exchange":"readers.dlx","x-dead-letter-routing-key":"readers-api"}}'
call "$C" POST "$CLOUD/bindings/%2F/e/readers/q/readers-api" '{"routing_key":"readers.#"}'

O="onprem:$ONPREM_PASSWORD"
call "$O" PUT "$ONPREM/exchanges/%2F/integration" '{"type":"topic","durable":true}'
call "$O" PUT "$ONPREM/queues/%2F/readers-bridge" '{"durable":true}'
call "$O" POST "$ONPREM/bindings/%2F/e/integration/q/readers-bridge" '{"routing_key":"readers.#"}'
call "$O" PUT "$ONPREM/parameters/shovel/%2F/readers-bridge" "{\"value\":{
  \"src-protocol\":\"amqp091\",\"src-uri\":\"amqp://\",\"src-queue\":\"readers-bridge\",
  \"dest-protocol\":\"amqp091\",\"dest-uri\":\"amqp://readers:$CLOUD_PASSWORD@rabbitmq-cloud:5672\",\"dest-exchange\":\"readers\",
  \"ack-mode\":\"on-confirm\",\"reconnect-delay\":5}}"

echo "Bridge ready."
