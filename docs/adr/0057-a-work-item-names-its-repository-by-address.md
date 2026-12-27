# ADR-0057: A work item names its repository by address, never by an ILD's own id

Amends [ADR-0049](0049-the-ild-block-carries-item-facts-in-the-workitem-server-contract.md): the Ild block gets version 3, and default writes fill in what is absent.

A work item said which repository it is about with an id from the database of the ILD that wrote it. That id means nothing in another ILD on the same board. At best it matches no repository there. In an ILD set up from the other's backup it does match, and once a repository was changed in either of them it matches the wrong one: an agent then works in the wrong repository, pushes there and opens a pull request, and nothing on the item shows the mistake. What two ILDs do share is where the repository lives.

## Decision

- **The item stores the repository's address**: a normalised, readable form of its URL, such as `github.com/example/widgets` or `dev.azure.com/example/project/widgets`. HTTPS and SSH URLs of one repository give the same address, and so do Azure DevOps's older host names, so two ILDs that clone the same repository differently still agree. Any other difference in host or port gives another address, such as an SSH URL on a port of its own or a second host name of the same server, so ILDs that share a board must reach a repository by the same host name.
- **Case does not count.** Addresses are lower case, because the big hosts ignore case and two ILDs may write one repository differently. Two repositories on a case-sensitive host whose paths differ only in case therefore share one address, and ILD cannot tell them apart; that is accepted.
- **It lives in the Ild block**, as `repositoryAddress` in block version 3. It is an item fact, and no tracker has a field for it.
- **Only the address decides.** An ILD looks it up among its own repositories and uses its own id from there on. The id on the item stays for older ILDs and to suggest a repository to a person; it never picks one by itself. It only chooses between repositories that already have the item's address.
- **No match means no start.** An item without an address, or with one this ILD does not have, stays where it is and says so on its card. So does one whose address several of its repositories have, when its stored id is none of theirs: that ILD cannot tell which is meant. Waiting is visible and cheap to repair; a run on the wrong repository is neither.
- **A repository has one address, that of its clone URL.** An address belongs to one repository per ILD: a second one with it is refused. Two entries that had one clone URL before addresses existed keep working, and an item uses the one it was made for.
- **Until a person has answered, the stored id still counts for reading.** The repository filter, the agents' lists and the backlog summary include such an item under the repository with its stored id. Nothing is started or written because of it.
- **A person says which repository an existing item belongs to, on the item.** It is asked on the item's Action tab, and one answer gives the address to every item with the same stored id and no address. The stored id only preselects a repository: it means something on the ILD that wrote it, and only a person knows which ILD that is. That answer never overwrites an address. No agent, chat or external agent can give it.
- **An address that no repository here has is answered the same way**, such as after a rename or a move. The question names the old address and suggests nothing. The answer replaces it on every item that names it, Done included, and only where the item still has it; items another ILD holds are left as they are, and ask again if they come back with it. The loop and agent names stay. It is the one write that overwrites an address, so it goes into the item's history, which keeps the old one; as with every default write, `updatedAt` stays. A person can add the repository or correct its URL instead, and the items then match without an answer.
- **An older ILD that changes an item's repository clears its address.** It sends an id and knows no address, so the stored one would name the previous repository. The item then waits for a person instead of starting there.

## Considered options

- **A hash of the address.** Rejected: nobody can read it, so a card could not say which repository is missing, and a wrong one could be neither recognised nor repaired.
- **The repository's display name.** Rejected: it is free text, and two repositories can share one.
- **The address first, the id when there is none.** Rejected: it keeps the very risk this decision removes, for exactly the items nobody has checked.
- **A list of other addresses on a repository.** Rejected: a person has to know the old address and type it in on each ILD, while the item that needs it can show it and ask.
- **One button that fills in every item from the stored ids.** Rejected: nobody finds it in the settings, and pressed on the wrong ILD it writes wrong addresses to the whole board at once.
- **Filling in addresses automatically at start-up.** Rejected: a second ILD on the same board would read the first one's ids as its own, and where they overlap it would write wrong addresses before anyone looked.

## Consequences

- After the upgrade no existing item that has a repository starts until a person has confirmed it. The same holds after restoring work items from an older backup, and for items an older ILD creates.
- A repository needs a URL that gives an address: one with a local path or a `file://` URL has none, so work items cannot use it.
- After a rename or a move each ILD needs the new URL. Items keep the old address until a person has answered for one of them; on an ILD that still has the old URL, the answer leaves them without a match.
- An issue link on a host the repository has left stays as it is; once no provider covers that host, ILD cannot read it and it has to be entered again with the new one ([ADR-0046](0046-a-work-item-links-an-issue-and-agents-only-propose-comments.md)).
- When the confirmed address is shared by several repositories and the stored id is not the chosen one's, confirming writes the chosen id too, so the answer holds.
- An ILD that lacks an item's repository does not know its default permissions, so it writes none and leaves that to one that has it.
