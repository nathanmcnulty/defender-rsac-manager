# DeviceControl.Projects

Portable offline library for .NET 11 or later. The library has no package or UI dependencies.

- Use `Project.Create` to build a project and `ProjectStore.Create` to save it to a new path in an existing directory. Keep the `ProjectSnapshot` returned by `Load`, `Create`, or `Save` as the expected revision for the next save. On a revision conflict, reload and reapply changes. Concurrent writers using the same path coordinate through a persistent adjacent `.lock` file. Save rechecks the destination revision after staging. Tools that write directly can still race with the final replacement.
- Project files use versioned JSON. Version 2 adds local policy packages and reviewed deny drafts, with draft-to-policy references validated on load and save. Version 1 files load with empty policy and draft collections and upgrade on the next save. Version 3 adds optional draft provenance. New reviews require version 3, and legacy reviews retain missing provenance even in mixed files. Saves otherwise use version 2 or retain an existing version 3. Older readers reject version 3. The store rejects unsupported versions, unknown properties, duplicate properties, and invalid data before producing a writable snapshot. Saves flush a temporary file in the project directory before replacing the destination. The original remains in place if validation or replacement fails.
- Each group is identified by its platform and ID. Both platforms reference the same inventory IDs. Use `Inventory.SetMembership` to replace one group's membership and `Inventory.Search`, `Inventory.GetDetail`, and `ProjectValidation.Validate` to inspect a project and report errors without writing it.
- Use `CsvImport.ReadHeaders` and `CsvImport.Preview` with separate readers positioned at the beginning. Map one column per field. Preview reports the starting physical line of each record. `InventoryImport.Preview` accepts mapped candidates from other sources and uses one-based candidate ordinals.
- Inventory identity is the case-insensitive combination of four-digit hexadecimal VID, PID, and optional trimmed serial number. A missing serial represents a model-level inventory item. Selectable duplicates resolve to the existing item or the first valid candidate with that identity. `InventoryImport.Apply` adds selected items to one group, preserves existing memberships, and requires the same immutable project instance that was previewed. To persist the result, save it against the snapshot from before the preview.

Run the tests with `dotnet test Tests` from this directory.


## Reviewed draft provenance

The desktop hashes the policy platform, format and exact primary and secondary payloads. A second hash covers the query, timespan and selected event (Timestamp, DeviceId, ReportId). If a custom query omits the event key, the exact selected JSON row is used instead, so changes to its formatting can produce a separate review. Each field uses a BinaryWriter presence flag followed for non-null values by a length-prefixed UTF-8 string. Both hashes use uppercase hexadecimal SHA-256. These support comparison only and cannot authenticate a file.

Resubmitting an unchanged review for the same source, event and policy revision leaves the project unchanged even if the request ID or result position changes. Different query text, event keys or review counts create separate drafts. The original row number is retained for reference.
