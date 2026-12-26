# ADR-0057: A work item names its repository by address, never by an ILD's own id

Amends [ADR-0049](0049-the-ild-block-carries-item-facts-in-the-workitem-server-contract.md): the Ild block gets version 3, and default writes fill in what is absent.

A work item said which repository it is about with an id from the database of the ILD that wrote it. That id means nothing in another ILD on the same board. At best it matches no repository there. In an ILD set up from the other's backup it does match, and once a repository was changed in either of them it matches the wrong one: an agent then works in the wrong repository, pushes there and opens a pull request, and nothing on the item shows the mistake. What two ILDs do share is where the repository lives.

## Decision

- **The item stores the repository's address**: a normalised, readable form of its URL, such as `github.com/example/widgets` or `dev.azure.com/example/project/widgets`. HTTPS and SSH URLs of one repository give the same address, and so do Azure DevOps's older host names, so two ILDs that clone the same repository differently still agree. Any other difference in host or port gives another address, such as an SSH URL on a port of its own or a second host name of the same server; that one goes in the repository's other addresses.
- **Case does not count.** Addresses are lower case, because the big hosts ignore case and two ILDs may write one repository differently. Two repositories on a case-sensitive host whose paths differ only in case therefore share one address, and ILD cannot tell them apart; that is accepted.
- **It lives in the Ild block**, as `repositoryAddress` in block version 3. It is an item fact, and no tracker has a field for it.
- **Only the address decides.** An ILD looks it up among its own repositories and uses its own id from there on. The id on the item stays for older ILDs and to suggest a repository to a person; it never picks one by itself.
- **No match means no start.** An item without an address, with one this ILD does not have, or with one that several of its repositories have, stays where it is and says so on its card. Waiting is visible and cheap to repair; a run on the wrong repository is neither.
- **A repository can have other addresses.** A renamed or moved repository keeps its old address as another one, so the items that name it still match and need no rewrite. An address belongs to one repository per ILD.
- **A person says which repository an existing item belongs to, on the item.** It is asked on the item's Action tab, and one answer gives the address to every item with the same stored id and no address. The stored id only preselects a repository: it means something on the ILD that wrote it, and only a person knows which ILD that is. An answer never overwrites an address. No agent, chat or external agent can give it.
- **An older ILD that changes an item's repository clears its address.** It sends an id and knows no address, so the stored one would name the previous repository. The item then waits for a person instead of starting there.

## Considered options

- **A hash of the address.** Rejected: nobody can read it, so a card could not say which repository is missing, and a wrong one could be neither recognised nor repaired.
- **The repository's display name.** Rejected: it is free text, and two repositories can share one.
- **The address first, the id when there is none.** Rejected: it keeps the very risk this decision removes, for exactly the items nobody has checked.
- **One button that fills in every item from the stored ids.** Rejected: nobody finds it in the settings, and pressed on the wrong ILD it writes wrong addresses to the whole board at once.
- **Filling in addresses automatically at start-up.** Rejected: a second ILD on the same board would read the first one's ids as its own, and where they overlap it would write wrong addresses before anyone looked.

## Consequences

- After the upgrade no existing item that has a repository starts until a person has confirmed it. The same holds after restoring work items from an older backup, and for items an older ILD creates.
- A repository needs a URL that gives an address, and no other repository of the same ILD may have that address.
- Changing a repository's URL to a new address without keeping the old one leaves its items without a match.
- An issue link on the host of one of a repository's other addresses is taken to be the issue with the same number on its current host. That holds after a rename or a move that kept the numbers, and not after one that did not.
- An ILD that lacks an item's repository does not know its default permissions, so it writes none and leaves that to one that has it.
