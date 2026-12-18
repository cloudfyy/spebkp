# Azure deployment

- [Build and deploy commands](../README.md)
- [Detailed configuration and worker setup](../docs/configuration.md)
- [Offline prerequisites for the Ubuntu Worker](../docs/configuration.md#install-the-worker-prerequisites)

The Worker VM receives deterministic resource IDs for its two user-assigned
identities so ARM can resolve both identity keys during `what-if`. The VM
module explicitly waits for the identity modules to finish; neither the
identity names nor their role assignments change.
