# DeviceControl.Projects

Portable offline library for .NET 8 or later. The library has no package or UI dependencies.

- Use `Project.Create` to build a project and `ProjectStore.Create` to save it to a new path in an existing directory. Keep the `ProjectSnapshot` returned by `Load`, `Create`, or `Save` as the expected revision for the next save. On a revision conflict, reload and reapply changes. Concurrent writers using the same path coordinate through a persistent adjacent `.lock` file.
- Project files use versioned JSON. The store rejects unsupported versions, unknown properties, duplicate properties, and invalid data before producing a writable snapshot. Saves flush a temporary file in the project directory before replacing the destination. The original remains in place if validation or replacement fails.
- Each group is identified by its platform and ID. Both platforms reference the same inventory IDs. Use `Inventory.SetMembership` to replace one group's membership and `Inventory.Search`, `Inventory.GetDetail`, and `ProjectValidation.Validate` to inspect a project and report errors without writing it.
- Use `CsvImport.ReadHeaders` and `CsvImport.Preview` with separate readers positioned at the beginning. Map one column per field. Preview reports the starting physical line of each record. `InventoryImport.Preview` accepts mapped candidates from other sources and uses one-based candidate ordinals.
- Inventory identity is the case-insensitive combination of four-digit hexadecimal VID, PID, and optional trimmed serial number. A missing serial represents a model-level inventory item. Selectable duplicates resolve to the existing item or the first valid candidate with that identity. `InventoryImport.Apply` adds selected items to one group, preserves existing memberships, and requires the same immutable project instance that was previewed. To persist the result, save it against the snapshot from before the preview.

Run the tests with `dotnet test Tests` from this directory.
