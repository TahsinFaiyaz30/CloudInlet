# CloudInlet connector gateway

This optional owner-operated gateway makes a selected folder available to CloudInlet Web. It uses the signed Windows x64 connector SDK and can run on an always-on Windows machine that can reach the storage. The browser connects to that machine using a short-lived CloudInlet ticket. File bytes stream from the selected provider into the HTTPS response. The gateway keeps only connector credentials, signed packages, configuration and bounded in-memory metadata.

## Configure one location

1. Install .NET 8 x64 on the gateway host. Build the tool from the CloudInlet checkout and use the current user's Windows identity for setup and operation.

   ```powershell
   dotnet build tools/CloudInlet.WebGateway/CloudInlet.WebGateway.csproj -c Release
   $gateway = Resolve-Path 'tools/CloudInlet.WebGateway/bin/Release/net8.0-windows/CloudInlet.WebGateway.dll'
   ```

2. Add the HTTPS gateway origin to a CloudInlet Web workspace. Copy the **workspace ID** and **connection ID** into a JSON file on the gateway host. Both IDs must belong to this location. Use a **dedicated** registry directory owned by the gateway's Windows user and a trusted HTTPS origin for the official website and authentication API. The listener needs a Kestrel HTTPS certificate installed for its hostname. A TLS-terminating reverse proxy may instead forward to an explicitly configured loopback HTTP listener. The browser still uses the public HTTPS address. Restrict write access to the configuration, connector registry and credential directory to the service account and its administrators.

   ```json
   {
     "workspaceId": "workspace-id-from-cloudinlet-web",
     "connectionId": "connection-id-from-cloudinlet-web",
     "apiOrigin": "https://api.cloudinlet.example",
     "webOrigin": "https://files.cloudinlet.example",
     "listenOrigin": "https://gateway.example:7443",
     "registryDirectory": "C:\\CloudInletGateway\\connector-registry",
     "location": {
       "provider": "example.readonly",
       "accountId": "sample-account",
       "containerId": "samples",
       "folderId": "root",
       "path": "",
       "displayName": "Sample files"
     }
   }
   ```

3. Import the selected signed connector and any required component packs into the gateway registry. Confirm the SHA-256 publisher fingerprint through the publisher's trusted channel. Import dependencies in dependency order. Official provider identities are pinned using the public identity distributed with CloudInlet.

   ```powershell
   dotnet $gateway import C:\CloudInletGateway\config.json C:\CloudInletGateway\connector.cipack PUBLISHER_FINGERPRINT
   ```

4. For connectors with an account secret, add an absolute `credentialFile` path to the config and pipe the credential into `dotnet $gateway protect C:\CloudInletGateway\config.json` through standard input from the owner's secret store. Supply the connector's SDK credential representation and any required non-secret `options`. The tool protects the credential with Windows current-user DPAPI, bound to the workspace, connection, provider and account. A connector that rotates credentials persists its replacement through the same protected file. Keep the desktop account vault under the existing desktop app's management.

   B2 accepts its SDK JSON fields `KeyId` and `ApplicationKey` and can use the physical B2 account ID as `accountId`; use a bucket- and prefix-restricted read-only key. A OneDrive connector session needs a separately obtained owner-authorized SDK token set and matching `options.clientId` and `options.tenant`. The sample connector needs no credential. A missing or revoked provider grant makes the source unavailable.

5. Run `dotnet $gateway roots C:\CloudInletGateway\config.json` for the provider's authenticated roots. Select the actual provider/account/container identity and folder ID. To expose a subtree, supply its real opaque `folderId` and root-relative provider `path`. The gateway walks the authenticated folder hierarchy before reading entries. Start it with the saved configuration.

   ```powershell
   dotnet $gateway serve C:\CloudInletGateway\config.json
   ```

## Browser protocol

- `GET /v1/files` returns `name` and `entries`. Each entry contains a stable scoped `id`, relative `path`, `size`, opaque `version`, `directory`, and optional MIME and modification metadata. Nested object keys also produce directory rows.
- `GET` or `HEAD /v1/content/{id}` verifies a version-bound source. It supports whole-file, suffix, and single HTTP byte-range reads, strong ETags and `If-Range` / `If-Match`. The browser may read `ETag`, `Content-Range` and `X-CloudInlet-Version` from the configured web origin.
- Every request requires a fresh positive response from `POST /api/tickets/inspect` on the configured API origin using the incoming bearer ticket. A ticket must match the configured workspace and connection, scope, rights and expiry. A guest sees selected immutable file IDs or descendants of an explicitly selected directory. New reads fail closed when the API cannot confirm access. A completed download can still be saved by its recipient.
- Owner capabilities are included in the file listing. Version history and trash use scoped connector reads. Conditional text editing requires `allowEdit: true` and a connector that can atomically verify the reviewed version. The two bundled providers currently keep text replacement unavailable.
- To enable owner-only file management, set `allowFileManagement: true` and install a signed pack implementing `WebOrganize` with the required provider permissions. For example, select the OneDrive drive root to copy or move within that drive. The browser submits reviewed item IDs, a destination folder ID (or null for the root) and a request ID to `POST /v1/organize`. Existing names cause a conflict. Unconfirmed provider operations can be checked by retrying the same request. The gateway stores protected pending checkpoints and small completed receipts in `gateway-state` beside the pack registry.
- Inventory construction is bounded to 20,000 rows by default, including generated folder rows. Select a narrower scope or set `maxEntries` up to 50,000. The gateway limits concurrent requests and allows up to four minutes for a polled owner inventory and 100 seconds for a recipient inventory. Each poll rechecks authorization. Only connectors reporting content-bound versions can serve version-safe downloads. Connector installation and configuration require access to the gateway machine.

The owner-only location and file listing let the Windows share dialog match the physical connector scope and verify the cloud versions of the selected local files. Install the updated gateway when using Explorer sharing. A guest ticket only exposes entries covered by its share.

## Isolated verification

Run from the checkout on Windows x64. This creates a fresh publisher key and packages the existing private sample connector. The runner starts a temporary HTTPS gateway with a pinned test certificate and a loopback ticket service. It checks publisher validation, account and share boundaries, revocation, byte ranges, source validators and CORS. Test output goes under the ignored `artifacts/web-gateway` directory.

```powershell
dotnet run --project tools/CloudInlet.WebGateway/Verification/Verification.csproj -c Release
```
