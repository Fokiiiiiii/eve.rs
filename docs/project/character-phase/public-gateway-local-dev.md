# Public gateway transport for local development

V24.01 uses TLS for the tier-discovery address `<tier>-public-gateway.evetech.net`. It uses clear-text HTTP/2 (h2c) whenever `EVE_PUBLIC_GATEWAY_ADDRESS` overrides that address. This behavior is in `eve-logic/publicGateway/grpc/connectionConfig.py:get_address`.

For the unmodified local client, point the override at the Host's h2c listener and leave the certificate variables unset:

```sh
export EVE_PUBLIC_GATEWAY=127.0.0.1:26102
export EVE_PUBLIC_GATEWAY_ADDRESS=127.0.0.1:26102
unset EVE_PUBLIC_GATEWAY_CERT_PATH
unset EVE_PUBLIC_GATEWAY_CERT_PASSWORD
```

The Host can also serve TLS on its gateway listener. Set `EVE_PUBLIC_GATEWAY_CERT_PATH` to a PKCS#12 file. If it is protected, set `EVE_PUBLIC_GATEWAY_CERT_PASSWORD` in the Host environment. To create a throwaway local certificate outside the repository:

```sh
openssl req -x509 -newkey rsa:2048 -nodes -days 30 \
  -subj '/CN=localhost' \
  -keyout /tmp/eve-gateway-local.key \
  -out /tmp/eve-gateway-local.crt
openssl pkcs12 -export \
  -inkey /tmp/eve-gateway-local.key \
  -in /tmp/eve-gateway-local.crt \
  -out /tmp/eve-gateway-local.pfx
export EVE_PUBLIC_GATEWAY_CERT_PATH=/tmp/eve-gateway-local.pfx
```

OpenSSL prompts for a PKCS#12 password; provide the same value through `EVE_PUBLIC_GATEWAY_CERT_PASSWORD` when starting the Host. The certificate and key stay outside the repository. A self-signed certificate is suitable for exercising the TLS listener with a test client configured to trust it. The V24.01 local address override always selects h2c, so it does not test TLS certificate validation. The tier-discovery TLS path requires a certificate chain trusted by the client's CA bundle and a matching host name.

With the gateway certificate configured, the Host also serves map tags, achievement definitions, and title definitions over HTTPS on the gateway's bind address. `EVE_PUBLIC_GATEWAY_CDN_PORT` sets the asset port (default `443`). If the TLS gateway already uses that port, it serves the assets itself. If the separate asset port cannot be bound, the Host logs the failure and continues serving the gateway.

The client's FlatBuffer downloader always connects to port `443`, so the Host offers a checkpoint URL only when it serves the assets there over TLS. An alternate port serves the files for HTTP clients that can select it. Without a TLS listener on `443`, the gateway returns no update and the game client keeps its cached or bundled content.

Gateway tokens use HS256. Set `EVE_PUBLIC_GATEWAY_TOKEN_KEY` to a base64-encoded key of at least 32 bytes to keep token verification stable across Host restarts and instances. When unset, the Host creates a random process-local key; tokens from a previous process then stop verifying after restart.

## A graphical client started without a launcher

Such a client sends a bearer token it makes itself (`tier: dev`, `region: local`, `sub: USER:EVE:<account>`), which the Host cannot verify, so every request is answered 401 and the client retries without pause. Set `EVE_DEV_PUBLIC_GATEWAY_CLIENT_TOKENS=1` on the Host to take these tokens from loopback addresses. Anyone who can reach the listener from the same machine can then name any account: never set it on a shared or remote server.
