# Offline Intune preview

In Policies, select the active platform and choose **Preview Intune fixture (offline)**.
The input is a local UTF-8 JSON file up to 8 MiB. Top-level property names must be unique.
Version 1 fixtures contain:

- `version` set to `1`, an explicit `tenantId` GUID, and a `resourceId`.
- `kind` set to `macCustomConfiguration`, `windowsProfile`, or `windowsReusableGroup`.
- `confirmedTemplateId` for a Windows profile or `confirmedDefinitionId` for a Windows reusable setting.
- `responses` mapping the Graph URL path, including the API version, to each response object. Use complete collection envelopes such as `{"value":[]}` for empty collections.

| Kind | Response paths |
| --- | --- |
| macOS custom configuration | `/v1.0/deviceManagement/deviceConfigurations/{id}` and its `/assignments` collection |
| Windows profile | `/beta/deviceManagement/configurationPolicies/{id}` and its `/settings` and `/assignments` collections |
| Windows reusable setting | `/beta/deviceManagement/reusablePolicySettings/{id}`, its `/referencingConfigurationPolicies` collection, and each referenced profile with its settings and assignments |

The merged bridge checks resource identity and shape against these fixture responses.
Tenant and confirmation values are fixture provenance. Effective targeting and Windows reference semantics are unknown.
Windows snapshots are preview-only. For a supported macOS configuration, confirm import to add the full
mobileconfig to the active local project and use the normal project Save action to keep it.
Assignment and scope metadata are displayed in the preview. The project retains the mobileconfig through its existing policy format.
