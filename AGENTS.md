# Human review and Git history

- Leave implementation and evidence changes uncommitted so they remain visible for human review.
- When the user authorises a commit after review, include all outstanding changes in the repositories covered by the request by default. Review the full diff and check that material destined for a public remote is suitable for publication. If any changes need to be excluded, stop and agree the scope with the user before committing or pushing.
- When the user asks to commit and push after review, consolidate local checkpoint commits that have never been pushed into one coherent commit per affected repository by default. Ask before rewriting any published history.
- Never push to any remote without a direct instruction to push in the current turn. Permission to commit does not authorise a push.
- Other changes to Git history, including amending, squashing, resetting, rebasing, merging or tagging, require a direct instruction after review unless covered by the unpublished checkpoint consolidation above.
- Earlier permission to commit or otherwise change Git history does not carry forward to later work.
- Apply this rule to this repository, its submodules, and independent repositories nested beneath it, including `.local`.
- Keep the private `.local` repository offline.
