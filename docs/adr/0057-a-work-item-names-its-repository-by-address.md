# ADR-0057: A work item names its repository by address, never by an ILD's own id

Amends [ADR-0049](0049-the-ild-block-carries-item-facts-in-the-workitem-server-contract.md): the Ild block gets version 3, and default writes fill in what is absent.

A work item said which repository it is about with an id from the database of the ILD that wrote it. That id means nothing in another ILD on the same board. At best it matches no repository there. In an ILD set up from the other's backup it does match, and once a repository was changed in either of them it matches the wrong one: an agent then works in the wrong repository, pushes there and opens a pull request, and nothing on the item shows the mistake. What two ILDs do share is where the repository lives.

## Decision

- **The item stores the repository's address**: a normalised, readable form of its URL, such as `github.com/example/widgets` or `dev.azure.com/example/project/widgets`. HTTPS and SSH URLs and the different host names of one provider give the same address, so two ILDs that clone the same repository differently still agree.
- **It lives in the Ild block**, as `repositoryAddress` in block version 3. It is an item fact, and no tracker has a field for it.
- **Only the address decides.** An ILD looks it up among its own repositories and uses its own id from there on. The id on the item stays for older ILDs and for filling in addresses; it never picks a repository.
- **No match means no start.** An item without an address, with one this ILD does not have, or with one that several of its repositories have, stays where it is and says so on its card. Waiting is visible and cheap to repair; a run on the wrong repository is neither.
- **A repository can have other addresses.** A renamed or moved repository keeps its old address as another one, so the items that name it still match and need no rewrite. An address belongs to one repository per ILD.
- **A person fills in existing items, once, on the ILD that owns them.** Only that ILD's ids are the ones on the items, and only a person knows which ILD that is. The button shows first what it will write. It never overwrites an address, so pressing it again is safe.
- **An older ILD that changes an item's repository clears its address.** It sends an id and knows no address, so the stored one would name the previous repository. The item then waits for a person instead of starting there.

## Considered options

- **A hash of the address.** Rejected: nobody can read it, so a card could not say which repository is missing, and a wrong one could be neither recognised nor repaired.
- **The repository's display name.** Rejected: it is free text, and two repositories can share one.
- **The address first, the id when there is none.** Rejected: it keeps the very risk this decision removes, for exactly the items nobody has checked.
- **Filling in addresses automatically at start-up.** Rejected: a second ILD on the same board would read the first one's ids as its own, and where they overlap it would write wrong addresses before anyone looked.

## Consequences

- After the upgrade no existing item that has a repository starts until the button is pressed. The same holds after restoring work items from an older backup, and for items an older ILD creates.
- A repository needs a URL that gives an address, and no other repository of the same ILD may have that address.
- Changing a repository's URL to a new address without keeping the old one leaves its items without a match.
- An ILD that lacks an item's repository does not know its default permissions, so it writes none and leaves that to one that has it.
