// Tether hosting on Azure. Authored 2026-11-26 (first deployed that day); reworked 2026-11-27 for ADR-022
// (docs/architecture/go-live-signin-adr.md): Google sign-in, invite-only, API always in Production. The ADR-022 version
// was first deployed on 2026-11-27 (Run A, access=team).
// Deployed by .github/workflows/deploy-azure-dev.yml as the `tether-deployer` identity, which holds Contributor on the
// resource group `tether-dev` and nothing else (scripts/azure/bootstrap-tether-dev.ps1). Read infra/README.md first.
//
// What this creates (all in the one resource group):
//   - Log Analytics workspace (container logs; daily cap so it stays inside the free allowance)
//   - Container Apps environment, Consumption only (no dedicated profile, no own network, no private endpoint,
//     no planned-maintenance window: each of those adds a USD 0.10 per hour management charge)
//   - PostgreSQL 16 Flexible Server, smallest Burstable size, TLS required, password sign-in
//   - Container app `tether-api`: INTERNAL ingress only, reachable only from inside the environment
//   - Container app `tether-web`: the only public entry, and only in an access mode that has a gate (see below)
//
// THE API ALWAYS RUNS AS PRODUCTION. This template has no Development branch and never sets a dev-login variable
// (ADR-022 R1): the only sign-in in Azure is Google sign-in limited to the Tether invite list. Missing Google, invite or
// key-ring values stop the deployment; they never fall back to anything.
//
// ACCESS MODES (parameter `access`, chosen per run in the deploy workflow):
//   - team     Microsoft Entra sign-in (Container Apps built-in authentication) in front of the web app, and Google
//              sign-in behind it. Used for the first Production run and as the rollback.
//   - invited  Built-in authentication declared OFF. Google sign-in plus the Tether invite list is the gate.
//   - closed   The web app gets INTERNAL ingress only. Built-in authentication is left as it is. In the workflow the
//              emergency stop (input access=closed) does NOT deploy this template: it changes the one ingress setting
//              with infra/scripts/close-web.sh, so it never depends on the values below. This template's closed mode
//              is the fallback of the workflow's fail-closed step when that one-setting change does not work.
//   An optional IP allowlist on the web ingress applies on top of either public mode. It is never a gate on its own.
//
// What the deploy identity cannot do, and how this file works around it:
//   - It cannot create role assignments, so there is no managed-identity image pull and no Key Vault access role.
//     Images are public packages on ghcr.io (the repository is public; nothing secret is in an image) and secrets are
//     Container Apps secrets. Anyone with Contributor on the resource group can read those secrets.
//   - It cannot touch Microsoft Entra, so the sign-in app registration is created by the Product Owner
//     (scripts/azure/create-signin-app.ps1) and only its client id and secret are passed in here.

targetScope = 'resourceGroup'

// ---------------------------------------------------------------------------------------------------------------------
// Parameters
// ---------------------------------------------------------------------------------------------------------------------

@description('Region for everything except (optionally) the database. Defaults to the resource group region (westus3).')
param location string = resourceGroup().location

@description('Region for the PostgreSQL server; empty means the main region. The deploy workflow picks it: the region of the server that already exists, otherwise the first region in its list that accepts a Burstable server (deploy run 1, 2026-11-26: westus3 answered SkuNotAvailable although not restricted for the subscription).')
param postgresLocation string = ''

@description('Container Apps environment name. scripts/azure/create-signin-app.ps1 reads its default domain by this name.')
param environmentName string = 'tether-dev-env'

@description('API container app name. It is also the internal host name the web image proxies to (http://<name>), which is baked into the web image at build time. Change it in the deploy workflow, not here.')
@minLength(2)
@maxLength(32)
param apiAppName string = 'tether-api'

@description('Web container app name. Part of the public host name and of the Entra redirect URI.')
@minLength(2)
@maxLength(32)
param webAppName string = 'tether-web'

@description('Full image reference for the API, for example ghcr.io/<owner>/tether-api:<commit sha>. Must be anonymously pullable.')
param apiImage string

@description('Full image reference for the web app. It must have been built with API_PROXY_TARGET=http://<apiAppName>.')
param webImage string

@description('Changes on every deploy (the workflow passes the run id). Forces a new revision so changed secrets are picked up.')
param deploymentStamp string = ''

// --- Access mode and gate ---

@description('''Who can reach the web app (ADR-022 section 2).
team: Entra sign-in in front (needs easyAuthClientId and easyAuthClientSecret). invited: built-in authentication declared off; Google sign-in and the invite list are the gate. closed: internal ingress only; built-in authentication is not touched.''')
@allowed(['team', 'invited', 'closed'])
param access string = 'closed'

@description('Ask for PUBLIC web ingress. Honoured only in the team and invited modes. false with access=team is pass 1 of a two-pass run: Entra sign-in is applied while the web app is still internal.')
param exposeWeb bool = false

@description('Client id of the Entra sign-in app registration the Product Owner created (scripts/azure/create-signin-app.ps1). Required for access=team.')
param easyAuthClientId string = ''

@description('Client secret of that app registration. Stored as a Container Apps secret, never in the template or its outputs.')
@secure()
param easyAuthClientSecret string = ''

@description('Entra tenant that issues the sign-in tokens. Defaults to the tenant of the subscription.')
param easyAuthTenantId string = tenant().tenantId

@description('Optional extra gate: IPv4 addresses or CIDR ranges allowed to reach the web app. Empty = no IP restriction. Never commit real addresses; the workflow passes them from a GitHub secret.')
param allowedIpRanges string[] = []

// --- Secrets (GitHub environment secrets, set once; see infra/README.md) ---

@description('PostgreSQL administrator password. Letters, digits, hyphen and underscore only (it is placed in a connection string). Applied to the server on every deploy, so the server and the app always agree.')
@secure()
@minLength(24)
param postgresAdminPassword string

@description('Security:RootSecret for the API: base64 of at least 32 random bytes. Must stay the same between deploys (ETags, idempotency keys and audit digests derive from it).')
@secure()
@minLength(44)
param rootSecret string

// --- Google sign-in, invite list, key ring (ADR-022 section 2). All required in every access mode. ---
// Defaults are empty on purpose: the guard below then stops the deployment with a plain message instead of a parameter error.

@description('Google OAuth client id (GitHub secret GOOGLE_CLIENT_ID, stored by scripts/azure/set-google-signin.ps1). Not a credential: it is public in every authorization URL.')
param googleClientId string = ''

@description('Google OAuth client secret (GitHub secret GOOGLE_CLIENT_SECRET). Stored as the Container Apps secret google-client-secret.')
@secure()
param googleClientSecret string = ''

@description('The Tether invite list: comma-separated, lower-case email addresses, 1 to 100 (GitHub secret TETHER_INVITED_EMAILS, written by scripts/azure/set-invites.ps1). Stored as the Container Apps secret invite-emails. Personal data: never in the template, its outputs or a log.')
@secure()
param invitedEmails string = ''

@description('Certificate that protects the sign-in cookie key ring: base64 of a PFX with no password (GitHub secret DP_CERT_PFX). Stored as the Container Apps secret dp-cert.')
@secure()
param dataProtectionCertificate string = ''

@description('The previous key-ring certificate, kept after a rotation so older keys still open (GitHub secret DP_CERT_PFX_PREVIOUS). Empty = none. Stored as the Container Apps secret dp-cert-previous.')
@secure()
param dataProtectionPreviousCertificate string = ''

@description('What Google sign-in does with an account that carries a hosted-domain claim (a school or work account). refuse is the default (ADR-022 R7, the Lead\'s reading, pending the Product Owner).')
@allowed(['refuse', 'allow'])
param hostedDomainPolicy string = 'refuse'

// --- Database ---

@description('PostgreSQL administrator login. The POC app connects as this login (it runs the migrations).')
param postgresAdminLogin string = 'tetheradmin'

@description('Database the API uses. ADR-022 R8: the first Production run starts on a NEW, empty database (tether_live), so no dev-login row ever sits next to a Google account. The earlier database `tether` is not declared here any more; an incremental deployment leaves it and its data on the server until the Product Owner deletes it.')
@minLength(1)
@maxLength(63)
param postgresDatabaseName string = 'tether_live'

@description('PostgreSQL compute size. Standard_B1ms is the smallest Burstable size.')
param postgresSkuName string = 'Standard_B1ms'

@description('PostgreSQL storage in GiB. 32 is the minimum.')
@minValue(32)
param postgresStorageGb int = 32

@description('How strictly the API checks the database certificate. VerifyFull checks the chain and the host name.')
@allowed(['VerifyFull', 'Require'])
param postgresSslMode string = 'VerifyFull'

@description('''Which addresses may open a connection to the database server (it has a public endpoint; see the note at the firewall rule).
azureServices: any address inside Azure (one rule; robust).
containerAppOutboundIps: only the addresses in postgresOutboundIpAddresses (tighter; they can change, so read them again before each deploy; UNVERIFIED).''')
@allowed(['azureServices', 'containerAppOutboundIps'])
param postgresFirewallMode string = 'azureServices'

@description('Used only when postgresFirewallMode is containerAppOutboundIps: the outbound IPv4 addresses the Container Apps environment reports, read before the deploy (for example `az containerapp show --resource-group <group> --name <web app> --query properties.outboundIpAddresses`). An empty list there means no rule, so the API cannot reach the database.')
param postgresOutboundIpAddresses string[] = []

// --- Sizing and cost ---

@description('API replicas kept running. 1 = always on (SignalR state, background reapers and sign-in sessions survive idle periods). 0 = sleeps after the cooldown and cold-starts on the next request.')
@minValue(0)
@maxValue(1)
param apiMinReplicas int = 1

@description('Web replicas kept running. 0 = sleeps when nobody is using it (a few seconds to wake).')
@minValue(0)
@maxValue(1)
param webMinReplicas int = 0

@description('Seconds without requests before a min-0 app scales to zero.')
@minValue(300)
@maxValue(3600)
param scaleToZeroCooldownSeconds int = 1800

@description('Syllabus worker poll interval in milliseconds (API default 300). Raised so an unused API stays under the Container Apps idle-billing thresholds.')
@minValue(300)
param apiSyllabusWorkerPollMs int = 1000

@description('Log Analytics daily ingestion cap in GB. 0.15 GB a day stays under the 5 GB a month free allowance.')
param logDailyCapGb string = '0.15'

@description('Tags applied to every resource.')
param tags object = {
  project: 'tether'
  env: 'dev'
  managedBy: 'infra/main.bicep'
}

// ---------------------------------------------------------------------------------------------------------------------
// Derived values and guards
// ---------------------------------------------------------------------------------------------------------------------

var apiPort = 8080 // src/api/Dockerfile: ASPNETCORE_HTTP_PORTS=8080
var webPort = 3000 // src/web/Dockerfile: PORT=3000

var cleanIpRanges = filter(map(allowedIpRanges, r => trim(r)), r => !empty(r))
var authOn = !empty(easyAuthClientId) && !empty(easyAuthClientSecret)
var ipGateOn = !empty(cleanIpRanges)
// Everything the Production API needs to offer Google sign-in to invited people and to keep its cookie keys.
var googleOn = !empty(googleClientId) && !empty(googleClientSecret) && !empty(invitedEmails) && !empty(dataProtectionCertificate)
// Built-in (Entra) authentication is ON only in the team mode.
var entraActive = access == 'team' && authOn
// The gate that makes public ingress acceptable. The IP allowlist is only an extra layer on top, never a gate on its own.
//   team:    Entra sign-in in front (the Production API with Google sign-in sits behind it).
//   invited: the Production API itself: Google sign-in limited to the invite list, and no dev login in this template.
//   closed:  none, and none needed: the ingress is internal.
var gateOn = access == 'team' ? entraActive : (access == 'invited' ? googleOn : false)

// Guards. Each one stops the deployment with a plain message instead of creating something unsafe. No message names a value.
var authHalfConfigured = empty(easyAuthClientId) != empty(easyAuthClientSecret)
// Same floor as infra/scripts/preflight.sh (/16), so a deployment started without the workflow cannot widen the allowlist.
var openIpRange = !empty(filter(cleanIpRanges, r => contains(r, '/') && int(last(split(r, '/'))) < 16))
var guardMessage = !googleOn
  ? 'googleClientId, googleClientSecret, invitedEmails and dataProtectionCertificate must all be set, in every access mode (run scripts/azure/set-google-signin.ps1 and scripts/azure/set-invites.ps1). The API has no other sign-in in Azure and never falls back to one.'
  : authHalfConfigured
      ? 'easyAuthClientId and easyAuthClientSecret must be set together (run scripts/azure/create-signin-app.ps1).'
      : openIpRange
          ? 'allowedIpRanges contains a range wider than /16. That is not an allowlist.'
          : (access == 'team' && !authOn)
              ? 'access is team but Entra sign-in is not configured (run scripts/azure/create-signin-app.ps1). Use access=invited or access=closed, or configure it.'
              : ''
// `guardsPassed` is read by the API (its Google settings) AND by the web ingress, so a failed guard stops the deployment
// before either app is written. Belt and braces: even if fail() were skipped, webExternal is false without a gate.
var guardsPassed = empty(guardMessage) ? true : fail(guardMessage)
var webExternal = guardsPassed && access != 'closed' && exposeWeb && gateOn

var webIpRestrictions = map(range(0, length(cleanIpRanges)), i => {
  name: 'allow-${i}'
  description: 'POC access gate (allowlist)'
  ipAddressRange: contains(cleanIpRanges[i], '/') ? cleanIpRanges[i] : '${cleanIpRanges[i]}/32'
  action: 'Allow'
})

var pgLocation = empty(postgresLocation) ? location : toLower(postgresLocation)
// The region is part of the name: a server left in state Failed in one region can never block the attempt in the next,
// and each region's server has its own name. (The first name, without the region, appeared in a public log on
// 2026-11-26 before that server was refused; it is no longer used.)
var postgresServerName = 'tether-dev-pg-${uniqueString(resourceGroup().id, pgLocation)}'
var logWorkspaceName = 'tether-dev-logs'

var webFqdn = '${webAppName}.${containerEnv.properties.defaultDomain}'
var apiInternalFqdn = '${apiAppName}.internal.${containerEnv.properties.defaultDomain}'
var webOrigin = 'https://${webFqdn}'
// ADR-022 section 2: the ONE redirect address. The same string is checked by the API at startup, compared by the outside
// smoke probe and printed for the Product Owner by scripts/azure/set-google-signin.ps1. Built from the environment's own
// domain, never from a request header.
var googleRedirectUri = '${webOrigin}/api/v1/auth/google/callback'

var stampEnv = empty(deploymentStamp) ? [] : [{ name: 'TETHER_DEPLOY_STAMP', value: deploymentStamp }]
var scaleToZeroCooldown = { cooldownPeriod: scaleToZeroCooldownSeconds }

// ---------------------------------------------------------------------------------------------------------------------
// Logs
// ---------------------------------------------------------------------------------------------------------------------

// Container stdout and stderr land here. The API already keeps lecture text and row values out of its logs (Program.cs
// log filters); keep read access to this workspace narrow anyway.
resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: logWorkspaceName
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30 // the first 31 days of retention are free
    workspaceCapping: { dailyQuotaGb: json(logDailyCapGb) } // ingestion stops for the day at the cap: a cost guard, not an alert
  }
}

// ---------------------------------------------------------------------------------------------------------------------
// Container Apps environment (Consumption only)
// ---------------------------------------------------------------------------------------------------------------------

resource containerEnv 'Microsoft.App/managedEnvironments@2025-01-01' = {
  name: environmentName
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logs.properties.customerId
        sharedKey: logs.listKeys().primarySharedKey
      }
    }
    // Only the built-in Consumption profile. Do NOT add a dedicated profile, a private endpoint or a maintenance window
    // here without a cost decision: each is billed USD 0.10 per hour (about USD 73 a month).
    workloadProfiles: [
      { name: 'Consumption', workloadProfileType: 'Consumption' }
    ]
    zoneRedundant: false
  }
}

// ---------------------------------------------------------------------------------------------------------------------
// PostgreSQL 16 Flexible Server
// ---------------------------------------------------------------------------------------------------------------------

resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: postgresServerName
  location: pgLocation
  tags: tags
  sku: { name: postgresSkuName, tier: 'Burstable' }
  properties: {
    version: '16'
    administratorLogin: postgresAdminLogin
    administratorLoginPassword: postgresAdminPassword
    authConfig: { passwordAuth: 'Enabled', activeDirectoryAuth: 'Disabled' }
    storage: { storageSizeGB: postgresStorageGb, autoGrow: 'Disabled' }
    backup: { backupRetentionDays: 7, geoRedundantBackup: 'Disabled' }
    highAvailability: { mode: 'Disabled' }
    // Public endpoint with firewall rules. A private (virtual network) database needs the Container Apps environment in
    // its own network too, and that adds a load balancer and public IP addresses billed at about USD 25 a month, the whole
    // budget. The deploy identity COULD create that; it is rejected on cost, not on permission. See infra/README.md.
    network: { publicNetworkAccess: 'Enabled' }
  }
}

resource postgresDatabase 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: postgres
  name: postgresDatabaseName
  properties: { charset: 'UTF8', collation: 'en_US.utf8' }
}

// Start and end 0.0.0.0 is Azure's "allow any address inside Azure" rule, including other customers' resources. They
// still need TLS and the random administrator password. Chosen as the default because the Consumption environment has no
// fixed outbound address.
resource postgresAllowAzure 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = if (postgresFirewallMode == 'azureServices') {
  parent: postgres
  name: 'AllowAllAzureServicesAndResourcesWithinAzureIps'
  properties: { startIpAddress: '0.0.0.0', endIpAddress: '0.0.0.0' }
  dependsOn: [postgresDatabase]
}

// Tighter alternative (UNVERIFIED, not used by infra/poc.bicepparam): one rule per address in postgresOutboundIpAddresses.
// The addresses are a parameter and are NOT read from the web app in this template. The web app waits for the API
// (see its dependsOn) and the API waits for these rules, so any read of the web app here is a circle. An `existing`
// reference to the same web app does not avoid it: with one, Azure refused the WHOLE template ("Circular dependency
// detected", Run A on 2026-11-27), even though this mode was off. Keep every resource this template deploys out of
// this module's inputs. When switching to this mode, delete the AllowAllAzureServicesAndResourcesWithinAzureIps rule
// by hand: an incremental deployment does not remove it.
module postgresAllowOutbound 'modules/postgres-firewall.bicep' = if (postgresFirewallMode == 'containerAppOutboundIps') {
  name: 'tether-postgres-firewall'
  params: {
    serverName: postgres.name
    ipAddresses: postgresOutboundIpAddresses
  }
  dependsOn: [postgresDatabase]
}

// Server parameters. One at a time (the server refuses parallel changes).
//  - require_secure_transport: TLS is required for every connection (also the server default; stated so it cannot drift).
//  - SB-01 (docs/security/syllabus-built-review.md): keep row and statement text out of the SERVER log. These three are
//    the ones whose Azure default differs from the repo baseline in docker-compose.yml. The other five (log_statement,
//    log_duration, log_min_duration_statement, log_min_duration_sample, log_parameter_max_length_on_error) already
//    default to the baseline value per docs/vendors/azure-platform-verification.md section 3.4.
// No diagnostic setting is created, so server logs are NOT exported to Log Analytics.
var postgresParameters = [
  { name: 'require_secure_transport', value: 'on' }
  { name: 'log_error_verbosity', value: 'terse' }
  { name: 'log_min_error_statement', value: 'panic' }
  { name: 'log_parameter_max_length', value: '0' }
]

@batchSize(1)
resource postgresConfiguration 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = [
  for p in postgresParameters: {
    parent: postgres
    name: p.name
    properties: { value: p.value, source: 'user-override' }
    dependsOn: [postgresDatabase, postgresAllowAzure, postgresAllowOutbound]
  }
]

// ---------------------------------------------------------------------------------------------------------------------
// API container app: internal ingress only
// ---------------------------------------------------------------------------------------------------------------------

resource api 'Microsoft.App/containerApps@2025-01-01' = {
  name: apiAppName
  location: location
  tags: tags
  properties: {
    environmentId: containerEnv.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        // Never reachable from the internet; only other apps in this environment (the web app). Keep this line exactly
        // `external: false`, alone, with this comment above it: release-guard.sh accepts trusted proxies only for that shape.
        external: false
        targetPort: apiPort
        transport: 'auto' // HTTP/1.1 and WebSocket upgrades (/hubs, /ingest)
        // The web image proxies to http://<apiAppName>. That hop stays inside the environment and never leaves it;
        // the https name contains a per-environment suffix that is unknown when the web image is built.
        allowInsecure: true
      }
      secrets: concat([
        {
          name: 'db-connection'
          // Password charset is limited to letters, digits, hyphen and underscore (checked by the workflow), so it cannot break out of the string.
          // GSS Encryption Mode=Disable: password sign-in only. Without it Npgsql 10 probes for Kerberos and the chiseled image
          // (no libgssapi) prints "Cannot load library libgssapi_krb5.so.2" to stderr on the first connection (keyword checked
          // against Npgsql 10.0.3 and the line confirmed gone, 2026-11-26).
          value: 'Host=${postgres.properties.fullyQualifiedDomainName};Port=5432;Database=${postgresDatabaseName};Username=${postgresAdminLogin};Password=${postgresAdminPassword};SSL Mode=${postgresSslMode};GSS Encryption Mode=Disable;Maximum Pool Size=20'
        }
        { name: 'root-secret', value: rootSecret }
        // ADR-022 section 2. These names are the contract with the API and with scripts/azure/set-invites.ps1 (it
        // rewrites `invite-emails` in place and restarts the API); do not rename one without the other.
        { name: 'google-client-secret', value: googleClientSecret }
        { name: 'invite-emails', value: invitedEmails }
        { name: 'dp-cert', value: dataProtectionCertificate }
      ], empty(dataProtectionPreviousCertificate) ? [] : [{ name: 'dp-cert-previous', value: dataProtectionPreviousCertificate }])
      // No `registries` entry: the images are public and pulled anonymously.
    }
    template: {
      containers: [
        {
          name: 'api'
          image: apiImage
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: concat(
            [
              // ADR-022 R1: a literal. There is no parameter, condition or branch that yields anything else, and no
              // dev-login variable is ever set (appsettings.json ships it false; the API refuses to start with it on
              // outside Development). infra/scripts/api-signin-mode.sh reads exactly these two facts from the live app.
              { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
              { name: 'ConnectionStrings__Default', secretRef: 'db-connection' }
              { name: 'Security__RootSecret', secretRef: 'root-secret' }
              // The origin the BROWSER uses (the web app), checked on every unsafe request and WebSocket upgrade.
              { name: 'Security__AllowedOrigins__0', value: webOrigin }
              // Host header the API accepts: the name the web proxy calls it by, plus its internal full name.
              // If every /api call answers 400, the platform is sending a different Host: see infra/README.md.
              { name: 'AllowedHosts', value: '${apiAppName};${apiInternalFqdn}' }
              // GLS-01, LD-2026-11-28: trust exactly one forwarded-header hop. The API takes the LAST X-Forwarded-For entry (ForwardLimit 1
              // in code) and only when the connecting peer is in one of these ranges. Measured (ADR-022 R6): Azure's public ingress appends
              // the real client address last and keeps what the client sent to its left, and the API's peer is a private IPv4 address.
              // Which private range was not measured, so all four private-use ranges are listed: the RFC 1918 three and 100.64.0.0/10
              // (shared address space, used inside cloud networks). None of them is routed from the internet. While the API's ingress is
              // internal its peers are inside this environment, so the ranges' width does not widen who can set the header; the ingress
              // does. Loopback, link-local and 0/8 are left out: no proxy of ours sits there. The API logs whether its peer was trusted
              // (ForwardedChainLog). SAFE ONLY WHILE THE API HAS NO PUBLIC INGRESS. What checks that, and no more:
              //  - before a deploy and in CI, release-guard.sh reads this file's TEXT (rules in its header): an app with a trusted-proxy
              //    setting must have a literally internal ingress, and an app that may be public must have settings it can read;
              //  - after a deploy, smoke.sh reads the LIVE API app and fails the run unless its ingress `external` and every additional port's `external` are false, and the live
              //    web app unless it has no trusted-proxy setting.
              // Neither watches the apps between deploys.
              { name: 'Security__TrustedProxyNetworks__0', value: '10.0.0.0/8' }
              { name: 'Security__TrustedProxyNetworks__1', value: '172.16.0.0/12' }
              { name: 'Security__TrustedProxyNetworks__2', value: '192.168.0.0/16' }
              { name: 'Security__TrustedProxyNetworks__3', value: '100.64.0.0/10' }
              { name: 'Database__MigrateOnStartup', value: 'true' }
              { name: 'Syllabus__Worker__PollMilliseconds', value: string(apiSyllabusWorkerPollMs) }
              // --- Google sign-in, invite list, key ring (ADR-022 section 2; the API refuses to start if one is wrong) ---
              // Plain value: the client id is public in every authorization URL. `guardsPassed` ties the API to the guards.
              { name: 'Auth__Google__ClientId', value: guardsPassed ? googleClientId : '' }
              { name: 'Auth__Google__ClientSecret', secretRef: 'google-client-secret' }
              { name: 'Auth__Google__RedirectUri', value: googleRedirectUri }
              { name: 'Auth__Google__Admission', value: 'allowlist' } // the only value the API accepts; open sign-up is not a setting
              { name: 'Auth__Google__HostedDomainPolicy', value: hostedDomainPolicy }
              { name: 'Auth__Invite__Emails', secretRef: 'invite-emails' }
              // The sign-in cookie keys live in the database (identity.data_protection_keys), protected by this certificate.
              { name: 'DataProtection__Certificate', secretRef: 'dp-cert' }
              // Deliberately NOT set:
              //  - Auth__DevLogin__Enabled: never, in any access mode (see above).
              //  - Security__TrustedProxies (single addresses): the networks above cover the peer.
              //  - RateLimiting__AuthStart*, AuthCallback*: the defaults in code apply (ADR-022 section 2, GLS-01).
              //  - DataProtection__KeysPath: honoured in Development only.
              //  - Ai__Provider, Speech__Provider, Docs__Provider, Syllabus__*: defaults are the mocks; the API refuses anything else.
            ],
            empty(dataProtectionPreviousCertificate) ? [] : [{ name: 'DataProtection__PreviousCertificates__0', secretRef: 'dp-cert-previous' }],
            stampEnv
          )
          probes: [
            {
              // Kestrel starts listening only after the migrations finish, so this also waits for the database.
              type: 'Startup'
              httpGet: { path: '/health/live', port: apiPort, scheme: 'HTTP', httpHeaders: [{ name: 'Host', value: apiAppName }] }
              initialDelaySeconds: 10
              periodSeconds: 20
              timeoutSeconds: 5
              failureThreshold: 10
            }
            {
              type: 'Liveness'
              httpGet: { path: '/health/live', port: apiPort, scheme: 'HTTP', httpHeaders: [{ name: 'Host', value: apiAppName }] }
              periodSeconds: 30
              timeoutSeconds: 5
              failureThreshold: 3
            }
            {
              // /health/ready opens a database connection. Probes have their own per-IP bucket in the API (60 a minute, apart
              // from the anonymous bucket, so other traffic cannot get them answered 429); these three together stay under 6 a minute.
              // The web proxy can reach /health through dot segments (/api/%2e%2e/health/live, GLS-01 review F4), so the API answers
              // 404 to a health request that carries X-Forwarded-For or X-Original-For (everything from outside does), whatever its
              // address. These probes send only a Host header, so they are answered; the first one logs its address range (shape only).
              // If one is ever refused, the API logs "A /health request was answered 404" and the revision never becomes ready.
              type: 'Readiness'
              httpGet: { path: '/health/ready', port: apiPort, scheme: 'HTTP', httpHeaders: [{ name: 'Host', value: apiAppName }] }
              periodSeconds: 30
              timeoutSeconds: 5
              failureThreshold: 3
            }
          ]
        }
      ]
      // Exactly one replica at most: hub connections, partial transcripts, rate limits and cookie keys live in memory.
      scale: union({ minReplicas: apiMinReplicas, maxReplicas: 1 }, apiMinReplicas == 0 ? scaleToZeroCooldown : {})
    }
  }
  dependsOn: [postgresDatabase, postgresAllowAzure, postgresAllowOutbound, postgresConfiguration]
}

// ---------------------------------------------------------------------------------------------------------------------
// Web container app: the only public entry, and only in an access mode that has a gate
// ---------------------------------------------------------------------------------------------------------------------

resource web 'Microsoft.App/containerApps@2025-01-01' = {
  name: webAppName
  location: location
  tags: tags
  properties: {
    environmentId: containerEnv.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: webExternal // false unless access is team or invited, exposeWeb is true AND that mode's gate is configured
        targetPort: webPort
        transport: 'auto'
        allowInsecure: false // http is redirected to https
        ipSecurityRestrictions: webIpRestrictions // any Allow rule makes the ingress deny every other address
      }
      // Kept in every mode while the Entra values exist, so going back to access=team is one pass. In the invited mode
      // nothing refers to it (see webAuthOff), so removing the Entra registration later cannot break a deployment.
      secrets: authOn ? [{ name: 'easyauth-client-secret', value: easyAuthClientSecret }] : []
    }
    template: {
      containers: [
        {
          name: 'web'
          image: webImage
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: stampEnv
          // TCP probes on purpose: with built-in sign-in on, an HTTP probe could be answered by the sign-in layer.
          probes: [
            { type: 'Startup', tcpSocket: { port: webPort }, initialDelaySeconds: 2, periodSeconds: 5, timeoutSeconds: 3, failureThreshold: 10 }
            { type: 'Liveness', tcpSocket: { port: webPort }, periodSeconds: 30, timeoutSeconds: 3, failureThreshold: 3 }
            { type: 'Readiness', tcpSocket: { port: webPort }, periodSeconds: 15, timeoutSeconds: 3, failureThreshold: 3 }
          ]
        }
      ]
      scale: union({ minReplicas: webMinReplicas, maxReplicas: 1 }, webMinReplicas == 0 ? scaleToZeroCooldown : {})
    }
  }
  // The API first, then the web app: new web code never runs against the previous API for the length of a rollout
  // (for example a sign-in page asking for /auth/methods before the API has it). Not a gate; an ordering nicety.
  dependsOn: [api]
}

// Built-in authentication ("Easy Auth"), declared EXPLICITLY in both public modes (ADR-022 section 2).
//
// team: every request to the web app, including /api, the SignalR negotiate POST and the /hubs and /ingest WebSocket
// upgrades, must carry the platform's sign-in session cookie or is redirected to Microsoft sign-in. Who may sign in is
// decided in Entra: the app registration is single-tenant and its enterprise application has "assignment required" on,
// so only users the Product Owner assigns get a token.
var webAuthOn = {
  platform: { enabled: true }
  globalValidation: {
    unauthenticatedClientAction: 'RedirectToLoginPage'
    redirectToProvider: 'azureactivedirectory'
  }
  httpSettings: { requireHttps: true }
  identityProviders: {
    azureActiveDirectory: {
      enabled: true
      registration: {
        clientId: easyAuthClientId
        clientSecretSettingName: 'easyauth-client-secret' // the Container Apps secret on the web app
        openIdIssuer: '${environment().authentication.loginEndpoint}${easyAuthTenantId}/v2.0'
      }
      validation: {
        allowedAudiences: [easyAuthClientId, 'api://${easyAuthClientId}']
      }
    }
  }
  login: {
    // Fixed 12 hours from sign-in. When it lapses, background requests are redirected to sign-in and fail until the
    // page is reloaded (see "Known limits" in infra/README.md).
    cookieExpiration: { convention: 'FixedTime', timeToExpiration: '12:00:00' }
    preserveUrlFragmentsForLogins: false
  }
}
// invited: the settings are written with the platform switched OFF. Leaving the resource out would NOT turn it off: an
// incremental deployment keeps a child resource it is no longer told about (ASSUMED ARM behaviour, and the reason for
// this block), so the Microsoft prompt would stay. No identity provider is listed, so nothing refers to the Entra secret.
// UNVERIFIED until the first invited run: that Azure accepts this body and takes the sign-in layer away in place.
var webAuthOff = {
  platform: { enabled: false }
  globalValidation: { unauthenticatedClientAction: 'AllowAnonymous' }
  httpSettings: { requireHttps: true }
  identityProviders: {}
}
// closed: not declared, so whatever is there stays (the ingress is internal, nothing is reachable either way).
resource webAuth 'Microsoft.App/containerApps/authConfigs@2025-01-01' = if (access != 'closed') {
  parent: web
  name: 'current'
  properties: entraActive ? webAuthOn : webAuthOff
}

// ---------------------------------------------------------------------------------------------------------------------
// NOT provisioned (placeholders only). All AI and speech providers are mocks in this deployment.
// Adding either needs the Product Owner to accept the vendor terms first (Marketplace and Anthropic terms for Claude),
// a spend decision, and the app code to support a real provider; today the API refuses to start with anything but mocks.
// ---------------------------------------------------------------------------------------------------------------------
// resource foundry 'Microsoft.CognitiveServices/accounts@<api-version>' = { kind: 'AIServices' ... }      // Claude on Microsoft Foundry
// resource speech  'Microsoft.CognitiveServices/accounts@<api-version>' = { kind: 'SpeechServices' ... }  // Azure AI Speech

// ---------------------------------------------------------------------------------------------------------------------
// Outputs (no secrets)
// ---------------------------------------------------------------------------------------------------------------------

@description('Public host name of the web app once it is exposed.')
output webFqdn string = webFqdn

@description('Redirect URI the Entra sign-in app registration must carry.')
output signInRedirectUri string = '${webOrigin}/.auth/login/aad/callback'

@description('True when the web app has public ingress after this deployment.')
output webIsPublic bool = webExternal

@description('Redirect address the Google OAuth client must carry (Google Cloud console, Authorized redirect URIs). The same value the API gets as Auth:Google:RedirectUri.')
output googleRedirectUri string = googleRedirectUri

@description('The access mode this deployment applied: team, invited or closed.')
output access string = access

@description('closed, entra, entra+ip, google or google+ip. Read by infra/scripts/smoke.sh to pick what an outside request must get.')
output accessGate string = access == 'closed' ? 'closed' : '${access == 'team' ? 'entra' : 'google'}${ipGateOn ? '+ip' : ''}'

output environmentName string = containerEnv.name
output environmentDefaultDomain string = containerEnv.properties.defaultDomain
output apiAppName string = api.name
output webAppName string = web.name
output postgresServerName string = postgres.name
output logWorkspaceName string = logs.name
