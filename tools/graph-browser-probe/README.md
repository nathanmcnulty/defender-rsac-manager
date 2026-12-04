# Graph browser authentication lab probe

This one-shot probe tests the system browser path with the existing Microsoft Graph Command Line Tools public client `14d82eec-204b-4c2f-b7e8-296a70dab67e`. It sends an authorization code request with S256 PKCE and explicit `response_mode=form_post` to a tenant-specific Microsoft Entra endpoint. It redeems one code and attempts one delegated Graph hunting read. Run it only in an authorized, isolated lab tenant.

Microsoft's announcement in issue #3629 schedules the default Graph PowerShell application's browser response change for **February 23, 2027, at 19:00 UTC**. The maintainer specifies `form_post`. A successful lab run establishes compatibility for that tenant, account, OS, browser, policy and time. The enforcement date and rollout scope come from the announcement. Verify enforcement separately through a Microsoft rollout confirmation or an authorized observation after rollout. [Issue #3629 and maintainer discussion](https://github.com/microsoftgraph/msgraph-sdk-powershell/issues/3629)

## Run the probe

Use Python 3.11 or later in a desktop session with a default browser. Linux also needs `xdg-open`. Use a disposable lab account with Defender advanced hunting access and the existing enterprise application's authorized delegated `ThreatHunting.Read.All` grant. Arrange required consent through the lab's approval process before running. Stop if the expected app, tenant, or permission differs from the browser prompt. Use direct HTTPS connectivity to public-cloud Entra and Graph. [Graph hunting API and permissions](https://learn.microsoft.com/en-us/graph/api/security-security-runhuntingquery?view=graph-rest-1.0)

From this directory, replace `LAB_TENANT_GUID` with the explicit GUID of the authorized lab tenant.

**Windows PowerShell**

```powershell
py -3 -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
.\.venv\Scripts\python.exe -B probe.py --tenant-id LAB_TENANT_GUID --confirm-lab
```

**macOS or Linux**

```sh
python3 -m venv .venv
.venv/bin/python -m pip install -r requirements.txt
.venv/bin/python -B probe.py --tenant-id LAB_TENANT_GUID --confirm-lab
```

- The OS assigns a free port on `127.0.0.1`. The redirect uses `http://localhost:<port>/` as the candidate for the existing registration, following Microsoft's system-browser guidance. RFC 8252 prefers a loopback IP literal, and Microsoft matches the redirect host and path. Registration compatibility and browser reachability over IPv4 loopback are live gates. Record a mismatch or timeout and stop that run. [Microsoft authorization code flow](https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-auth-code-flow), [Microsoft redirect matching](https://learn.microsoft.com/en-us/entra/identity-platform/reply-url#localhost-exceptions), [RFC 8252 §§7.3 and 8.3](https://www.rfc-editor.org/rfc/rfc8252.html#section-7.3)
- The listener closes after the first valid matching POST or after 180 seconds. Ctrl+C cancels. Exit 0 means the callback, token exchange, and Graph HTTP 200 succeeded. The fixed hunting query looks back one hour, takes at most one row and projects a constant. An empty result can still return HTTP 200. The probe discards the Graph response body.
- The token exchange and Graph request each have a 15-second wall-clock budget that covers response cleanup. The CLI stops and reaps the HTTP worker when either budget expires or you press Ctrl+C. Graph starts only after the token stage completes within budget. Worker startup counts toward the token budget. If the OS delays creating the process, the probe checks the budget as soon as creation returns and sends the worker no credentials if it has already expired.
- Exit 1 reports a sanitized failure stage. For a browser error or an HTTP 401/403, use the separate evidence workflow below to investigate policy, grant, or hunting access. The probe keeps OAuth material in process memory and requests only the hunting scope. It has no credential cache, token dump, device-code path, or alternate client.

## Collect evidence separately

1. For each Windows, macOS, and Linux run, record the probe commit, OS and browser versions, a lab-tenant alias, UTC start and end time, whether the browser session was fresh or reused, the sanitized terminal result and exit status. Record whether a visible MFA challenge occurred, was canceled, or was completed. For an enforced-policy comparison, use an already authorized lab policy and record its intended grant control and mode. Keep policy changes and evidence collection outside the probe.
2. An authorized log reader opens **Microsoft Entra admin center → Entra ID → Monitoring & health → Sign-in logs → Interactive user sign-ins**. Match the UTC window, lab account and the Graph Command Line Tools application ID. Confirm the Graph resource where shown. View **Authentication Details** for the root method, MFA requirement, result and whether a prior MFA claim satisfied the requirement. View **Conditional Access** for the applied policy, grant control, result and report-only status. Recheck after aggregation if fields are incomplete. [MFA log interpretation](https://learn.microsoft.com/en-us/entra/identity/authentication/howto-mfa-reporting), [Conditional Access log details](https://learn.microsoft.com/en-us/entra/identity/monitoring-health/how-to-view-applied-conditional-access-policies)
3. Share a hand-transcribed record using aliases for the tenant, account and policy. Remove user and device identifiers, IPs and locations, tenant IDs, and raw request or correlation IDs. Keep any lookup IDs in authorized lab storage. Keep browser URLs, callback bodies, tokens, codes, cookies, raw log exports and network captures out of shared evidence.
4. Record three findings independently: whether the probe completed the delegated read, how the matched event's MFA and Conditional Access were evaluated, and whether the scheduled rollout was independently verified. A visible prompt alone is insufficient to attribute a policy outcome. If the sign-in record is missing or ambiguous, mark MFA/Conditional Access evidence pending.

## Offline verification

After installing requirements, run `python -B -m unittest -v` with the virtual environment's Python. Tests use a real loopback callback, a synthetic browser POST, and synthetic token and Graph exchanges. The HTTP deadline tests hold requests or cleanup open on IPv4 loopback and check that the supervisor returns, reaps the worker, and prevents Graph dispatch after a token timeout. Run those tests alone with `python -B held_http_evidence.py`. The desktop browser launch, existing registration, tenant permissions, MFA and Conditional Access remain live lab checks.
