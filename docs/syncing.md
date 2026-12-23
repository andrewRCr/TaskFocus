# How syncing works

TaskFocus runs as a web app and a Windows app over one API. Each app works on its own copy of your tasks, so an edit
shows at once and the network can be slow or gone. Syncing is what gets that edit stored, and brings in what your
other devices changed. Both apps share this code: `UserInterface/TaskFocusUI.Library`.

## The idea

**Keep every change until the server has confirmed that exact change.** A request can fail on the way, or be stored
and lose its reply, and the app can't tell which. So nothing is taken as saved because it was sent, only because the
server answered.

Two records make that work:

- the **queue** says which rows need a request;
- the **pending fields** say which values you changed on this device, such as "the name of task 12".

A reply clears only the fields that request carried. If you edit the same task again while it is being saved, the
newer edit stays pending and goes next. This is how tasks, projects and contexts work; your name and settings are
simpler, as described under [Two devices](#two-devices).

## Saving a change

To save a task it already has, the app:

1. fetches the server's row as it is now;
2. lays your pending fields over it;
3. sends the whole row back.

So if you rename a task here and star it on your phone, both changes last. If you rename it in both places, the last
save wins.

A new task, project or context carries a key the app made up (`Idempotency-Key`). If the reply never comes, the app
sends the same request with the same key, and the server returns the row it already made instead of a second one.

New projects and contexts go before tasks, because tasks need their IDs. Deleting a project goes after the changes to
its tasks.

## When it happens

| | Web app | Windows app |
|---|---|---|
| **Sends** | a quarter of a second after an edit | every three minutes |
| **Fetches** | every three minutes | every three minutes |
| **After a failed send** | tries again after 1, 4, 15, then every 30 seconds; if the server refused the change, after your next edit or at the next sync | tries again at the next sync |

Both also sync when you ask for it in Settings, and the Windows app when you add a project or context.

A full sync sends what is waiting, then fetches everything: no "changed since", so a change isn't missed because two
devices' clocks disagree. Changes still waiting are laid back on top of what arrives. The page is redrawn only if
something on it is different, so a sync that brings nothing new doesn't disturb you while you type.

## Two devices

- **Different fields of one task:** both changes are kept.
- **The same field:** the last save wins.
- **A row deleted elsewhere** is removed here too. If you had an unsaved edit to it, a notice says so.
- **A project deleted while another device files a task under it:** the task is kept,
  without the project.
- **Your name and settings** are saved as one row each. If two devices changed the same one, the later change wins,
  by the clock of the device it was made on, and the other device takes it over.

## Signing out and closing

When you sign out, or close the Windows app, the app first saves what is waiting, for up to 15 seconds. If that fails,
it asks whether to stay or leave without those changes. A browser tab can't wait like that, so the browser warns you if
something isn't saved yet.

## What it doesn't promise

- Unsaved changes are held in memory only. If the app crashes before they are sent, they are gone.
- Between fetching a row and sending it back there is a short gap. A change another device stores in that gap is
  overwritten.
- A change made on one device shows on another at its next fetch, not at once.

These are deliberate limits for an app one person uses on a couple of devices. Closing them would take version checks
on the server and a store on each device.

## In the code

| File in `Data/Services/Synchronization/` | What it does |
|---|---|
| `DataSyncService.cs` | one full sync, from start to finish |
| `DataSyncService.Schedule.cs` | when to send, sync and try again |
| `DataSyncService.Leaving.cs` | saving before signing out or closing |
| `DataSyncService.Push.cs` | the order things are sent in |
| `DataSyncService.Tasks.cs` | sending tasks |
| `DataSyncService.Collections.cs` | sending projects and contexts |
| `DataSyncService.Account.cs` | your name and settings, both ways |
| `DataSyncService.Pull.cs` | fetching, and fitting it to what is waiting |

What is pending and what was confirmed is kept in `Data/State/ClientSession.cs`. `TwoDeviceTests` runs the real client
twice against the real API and SQL Server, and is a good place to see the rules at work.
