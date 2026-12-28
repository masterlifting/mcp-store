// role: reusable module/helper
// The DiffPlex version must match workflow/Workflow.fsproj because scripts have no shared version mechanism.
#r "nuget: DiffPlex, 1.9.0"
#load "../domain/Computation.fs"
#load "../domain/Workflow.fs"
#load "../protocol/Git.fs"
#load "../protocol/Confirmation.fs"
#load "../protocol/Adapter.fs"
