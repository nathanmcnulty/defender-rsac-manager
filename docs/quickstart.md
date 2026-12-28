# Five-minute offline policy review

Use [Preview 4](https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.4) or a [current-source .NET 11 build](../packaging/README.md#current-source-build-and-portable-requirements). If you downloaded Preview 2, use its [sample walkthrough](https://github.com/nathanmcnulty/defender-rsac-manager/blob/v0.1.0-preview.2/docs/admin-guide.md#try-the-offline-workflow).

1. **Open the sample.** Choose **Try the offline sample** and save the project in a local folder. Open **Policies** and select **Sample Windows policy** under **Project policy**. The sample works offline on all three desktop platforms.
2. **Make a working copy.** Choose **Create working copy**, name it `Practice copy`, and select **Create copy**. Select the **Block media** rule, choose **Edit selected item**, and change **Name** to `Block media - practice`. Leave the group selections as they are and choose **Apply**. This is a naming change, with the rule action and device scope preserved.
3. **Review the change.** On **Practice copy**, choose **Compare** and select **Sample Windows policy** as the baseline. Expect one modified rule and the before-and-after name. Choose **Export compared handoff** and select a parent folder. Keep the generated `Policy-handoff-…` folder together.
4. **Verify and keep the work.** Read `Review.md` in the handoff folder. From a checkout of this repository with Python 3, run the command below. Then choose **Save**, **Close project**, and **Open project** to confirm both policies are present.

   ```sh
   python3 packaging/verify_policy_handoff.py "/path/to/Policy-handoff-…"
   ```

![The comparison in the .NET 11 preview showing the original and working-copy rule names](screenshots/offline-policy-comparison.png)

The Windows handoff contains `Groups.xml`, `PolicyRules.xml`, `Review.md`, and `manifest.json`. The verifier checks the three payload files against the manifest. For a real handoff, review the actual policy scope and validate on a disposable target endpoint before deploying.

To practice CSV import, open **Groups**, select **Windows practice group**, then choose **Try practice CSV**. The preview shows one ready row, one duplicate, and one invalid row. Choose **Select ready rows** and **Apply selected** to add only the ready device to inventory.

Ready to work from an observed denial? Follow the [reviewed exception walkthrough](admin-guide.md#try-the-offline-workflow).

Starting from your own inventory? [Build a Windows policy from a blank project](admin-guide.md#start-a-windows-policy-without-xml).
