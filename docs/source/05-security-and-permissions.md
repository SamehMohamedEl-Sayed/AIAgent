# Security and Permissions

*Authentication, the RBAC + ABAC model, encryption, rate limiting and the audit
trail.*

## Authentication

Two schemes share every endpoint.

### JWT bearer

Issued by `POST /api/v1/auth/login`. The token embeds the user's roles **and
their effective permissions** as claims, so an authorisation check costs no
database round-trip.

The trade-off is explicit: a revoked permission remains valid until the token
expires. Two mitigations are in place — keep `AccessTokenMinutes` short (30 in
the production config), and note that `PermissionAuthorizationHandler` falls back
to a live evaluation when a permission is *absent* from the token, so a newly
granted permission takes effect immediately even if a revoked one lingers.

### API keys

Presented as `X-Api-Key`. A key looks like `as_{prefix}_{secret}`:

* the **prefix** is a non-secret lookup handle stored in clear and indexed;
* only a **hash of the whole key** is persisted.

A database leak therefore yields no usable credentials. The plaintext is returned
exactly once at issue time and is unrecoverable afterwards.

A key with explicit scopes gets exactly those permissions. A key without scopes
inherits its owner's effective set — so a scoped key can be strictly weaker than
the human who owns it, which is the normal way to grant a service the minimum it
needs.

`RotateAsync` issues a replacement carrying the same scopes and leaves the old
key working for `ApiKeyRotationOverlapMinutes` (default 60), so callers migrate
without an outage.

## Authorisation

### RBAC with inheritance

Effective permissions are:

```text
(permissions of every role held, plus every ancestor role)
  ∪ (direct grants on the user)
  −  (explicit denials on the user)
```

**A denial always wins**, from any source. This is what makes it safe to grant a
broad role and then carve out an exception.

Built-in roles and the inheritance chain:

```text
Admin → Manager → SeniorAgent → Agent → User → Viewer
                → Auditor    → Viewer
```

Inheritance is resolved at **evaluation time**, not copied at assignment time.
Changing the hierarchy therefore changes effective permissions immediately, with
no re-seeding. The walk tracks visited role names, so a misconfigured cycle
terminates instead of looping.

Effective permissions are cached for `Authorization:PermissionCacheSeconds`
(default 300). Every command that changes a grant calls
`IPermissionEvaluator.InvalidateAsync`, so the change takes effect on the next
request.

### ABAC policies

Attribute rules come from configuration, so access can be tightened without a
deployment:

```json
"Authorization": {
  "Policies": [
    {
      "Name": "deny-high-value-contract-outside-hours",
      "Actions": [ "agent.execute:CreateContract", "agent.execute:UpdateWakalaStatus" ],
      "ResourceTypes": [ "agent" ],
      "Conditions": [ "time.hour lt 6" ],
      "Effect": "Deny",
      "Priority": 10,
      "Reason": "Contract changes are not permitted outside business hours."
    }
  ]
}
```

Rules are evaluated in `Priority` order and the first match wins. With no
matching rule the request is **allowed**, because RBAC has already authorised the
underlying permission — ABAC here narrows, it does not grant.

Condition grammar is `attribute op value`:

| Operator | Meaning |
| --- | --- |
| `eq`, `ne` | case-insensitive string comparison |
| `gt`, `ge`, `lt`, `le` | numeric comparison |
| `in` | membership in a comma-separated list |
| `contains` | substring |
| `matches` | regular expression, evaluated with a 100 ms timeout |

Well-known attributes are `user.id`, `tenant.id`, `resource.id`,
`resource.type` and `action`; anything else is read from the context's attribute
bag. An unknown attribute or unparsable operand **fails the condition**, so a
typo cannot silently widen access.

### The three checkpoints

A capability call is authorised three times, at decreasing granularity:

1. **API policy** — `[RequiresPermission(...)]` on the controller action.
2. **Pipeline** — `AuthorizationMiddleware` checks `agent.execute` and runs the
   ABAC evaluation.
3. **Agent** — `BaseAgent` checks the capability's own `RequiredPermissions`.

The repetition is intentional: each layer is reachable independently (the hub
bypasses controllers, agent-to-agent calls bypass the API entirely), so each
enforces its own precondition.

## Cryptography

| Concern | Mechanism |
| --- | --- |
| Secrets at rest | AES-256-GCM (`AesSecretProtector`) |
| Passwords | PBKDF2-HMAC-SHA512, 210,000 iterations, 16-byte salt |
| API key digests | SHA-256, compared in fixed time |
| Webhook signatures | HMAC-SHA256 over `{timestamp}.{payload}` |
| Tokens | HS256, signing key ≥ 32 bytes |

GCM is used rather than CBC so ciphertext is authenticated: tampering is detected
on decryption instead of producing garbage plaintext. The stored layout is
`nonce ‖ tag ‖ ciphertext`, base64-encoded, with a fresh random nonce per
operation — encrypting the same value twice yields different ciphertext, which
prevents correlation.

Password hashes are self-describing (`{iterations}.{salt}.{hash}`), so the
iteration count can be raised without invalidating existing hashes;
`NeedsRehash` flags stale ones for upgrade on next sign-in.

**If `Security:EncryptionKey` is not configured, a volatile key is generated and
a warning is logged.** Anything encrypted under it becomes unreadable after a
restart. Always configure a persistent key outside development.

## Brute-force protection and session management

`User.RecordFailedLogin` counts failures and locks the account for fifteen
minutes after five. The login endpoint returns the **same response** for an
unknown address and a wrong password, so it cannot be used to enumerate accounts.

`SecurityStampChangedAt` is updated on password change, MFA change and
deactivation, providing the hook for global sign-out.

## Rate limiting

A sliding window, not a fixed one. A fixed window lets a caller send a double
burst by straddling the boundary; the sliding window counts events in the
trailing period from *now*, so it cannot. Counters live in the distributed cache,
so the limit is shared across instances.

Three scopes apply:

| Scope | Key | Configured by |
| --- | --- | --- |
| `http` | tenant, else user, else IP | `Security:DefaultRateLimitPerMinute` |
| `agent` | tenant | agent configuration `rateLimitPerMinute` |
| `webhook` | subscription | per-subscription `RateLimitPerMinute` |

Responses carry `X-RateLimit-Limit`, `X-RateLimit-Remaining` and
`X-RateLimit-Reset`; a refusal adds `Retry-After`. Health and metrics endpoints
are exempt so they stay reachable under load.

## Transport and headers

Every response carries:

```text
X-Content-Type-Options: nosniff
X-Frame-Options: DENY
Referrer-Policy: no-referrer
Permissions-Policy: geolocation=(), microphone=(), camera=()
Content-Security-Policy: default-src 'none'; frame-ancestors 'none'
Strict-Transport-Security: max-age=31536000; includeSubDomains   (HTTPS only)
```

The CSP is maximally restrictive because the API returns JSON only. CORS is
closed unless `Cors:AllowedOrigins` is populated — there is no permissive default.

## Audit trail

Two separate stores, so they can be retained differently and shipped to different
destinations:

* **`AuditEntries`** — entity mutations, written by the interceptor. Because it
  is an interceptor rather than a call site, the trail cannot be bypassed by
  forgetting to log.
* **`SecurityEvents`** — sign-in attempts, permission denials, key use. Written
  through `IAuditService`, which swallows and logs its own failures: losing an
  audit row is bad, but failing the user's request because auditing is
  unavailable is worse, and the application log retains the record.

## Customising security

### Adding a permission

```csharp
// SharedKernel/Constants/SystemConstants.cs
public const string ApproveDisbursement = "wakala.disbursement.approve";
```

`Permissions.All` is reflected, so the new constant appears automatically in
`GET /api/v1/admin/permissions`. Add it to the relevant role bundles in
`Roles.DefaultPermissions`, then use it:

```csharp
[RequiresPermission(Permissions.ApproveDisbursement)]          // controller
[AgentCapability("Approve", RequiredPermissions = [Permissions.ApproveDisbursement])]
```

Existing tenants keep their seeded roles; grant the new permission with
`POST /api/v1/admin/roles` or the per-user override endpoint.

### Adding a custom role

```http
POST /api/v1/admin/roles
{
  "name": "ContractReviewer",
  "description": "Reviews but cannot create contracts.",
  "parentRoleName": "Viewer",
  "permissions": ["wakala.contract.review", "wakala.audit.view"]
}
```

### Adding an ABAC rule

Append to `Authorization:Policies`. To make an attribute available, add it to the
attribute bag where the evaluation context is built — for agent execution that is
`AuthorizationMiddleware`:

```csharp
Attributes = new Dictionary<string, string?>
{
    ["agent.name"]   = context.AgentName,
    ["capability"]   = request.Capability,
    ["time.hour"]    = DateTimeOffset.UtcNow.Hour.ToString(),
    ["contract.amount"] = context.GetItem<string>("contract.amount")   // your addition
}
```

### Replacing the password hasher

Implement `IPasswordHasher` and register it before `AddInfrastructure`:

```csharp
builder.Services.AddSingleton<IPasswordHasher, Argon2PasswordHasher>();
```

`NeedsRehash` lets you migrate existing users transparently on their next
sign-in.

### Adding an authentication scheme

Register it alongside the existing two in `AddApiSecurity` and add it to the
default policy's accepted schemes:

```csharp
.AddOpenIdConnect("corporate", options => { /* ... */ });

options.DefaultPolicy = new AuthorizationPolicyBuilder(
        JwtBearerDefaults.AuthenticationScheme,
        ApiKeyAuthenticationOptions.Scheme,
        "corporate")
    .RequireAuthenticatedUser()
    .Build();
```

### Production checklist

- [ ] `Security:Jwt:SigningKey` set from a secret store, ≥ 32 bytes
- [ ] `Security:EncryptionKey` set to a persistent base64 32-byte value
- [ ] `Security:Jwt:AllowHttp` left `false`
- [ ] Seeded administrator password changed
- [ ] `Cors:AllowedOrigins` restricted to known front ends
- [ ] `Infrastructure:MigrateOnStartup` and `SeedOnStartup` both `false`
- [ ] `AccessTokenMinutes` reduced to 15–30
