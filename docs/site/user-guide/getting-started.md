# Getting started

This walkthrough takes you from the first launch to a tested collection: a workspace, a request, an environment variable, a test and a run. [Install](install.md) PostFree first. You don't need an account or a server.

The screenshots use `http://api.acme.example`, a made-up address that doesn't answer. Use your own API, or the public test API `https://jsonplaceholder.typicode.com`: it has the same `/users/1` path, and every step below works with it.

## 1. Start PostFree

With no workspace open, PostFree shows its start page.

![The PostFree start page with the cards Create workspace, Open folder, Import and Sign in](../images/user-guide/getting-started-welcome.png)

If you already have a Postman, Insomnia or OpenAPI file, **Import** brings it into a new workspace. See [Import and export](import-export.md).

## 2. Create a workspace

Click **Create workspace** and pick a new or empty folder. The workspace is named after the folder, and it opens on its **Home** page.

![The Home page of a new, empty workspace, with buttons to create a collection or add sample requests](../images/user-guide/getting-started-workspace.png)

A workspace is a folder of JSON files and a git repository, and PostFree commits your saved changes to it. See [Workspaces](workspaces.md).

To look around with ready-made requests instead, click **Add sample requests**.

## 3. Send a request

1. Click **Create a collection**, type a name such as `Users API` and press Enter.
2. Press Ctrl+N for a new HTTP request, type a name such as `Get user` and press Enter.
3. Type the address in the URL box: `https://jsonplaceholder.typicode.com/users/1`.
4. Click **Send** (Ctrl+Enter).
5. Click **Save** (Ctrl+S) to keep the request.

![The Get user request after a send: the URL and Send button at the top, the 200 OK status and the JSON body below](../images/user-guide/getting-started-send.png)

The response shows below the request with its status, time and size. See [HTTP requests](http-requests.md) and [Response viewer](responses.md).

## 4. Use an environment variable

A variable keeps the server's address in one place, so the same request can work against several servers.

1. Click **+** in the sidebar's **ENVIRONMENTS** section and name the environment `Local`.
2. Add a variable named `base_url`. Put the address without the path in **Initial value**: `https://jsonplaceholder.typicode.com`.
3. Save with Ctrl+S.
4. Pick **Local** in the environment box at the right of the toolbar.

![The environments tab with the Local environment, its base_url variable, and Local picked in the toolbar](../images/user-guide/getting-started-environment.png)

Now go back to the request, change its URL to `{{base_url}}/users/1` and send it again.

Initial values are saved in the workspace and shared with everyone who uses it. For a value that should stay on your computer, use **Current value**. See [Variables and environments](variables.md).

## 5. Add a test

A test checks the response each time the request is sent.

1. Open the request's **Scripts** tab.
2. Click **+** beside **Post-response**.
3. Type this script:

   ```javascript
   pf.test('status is 200', () => {
     pf.response.to.have.status(200);
   });

   pf.test('has a name', () => {
     pf.expect(pf.response.json()).to.have.property('name');
   });
   ```

4. Save, send, and open the response's **Tests** tab.

![The Scripts tab with two tests in a post-response step, and the response's Tests tab showing both passed](../images/user-guide/getting-started-test.png)

**Snippets** above the editor inserts common tests. See [Scripts](scripts.md).

## 6. Run the collection

Click **Run** (the play button) in the toolbar, or right-click the collection and choose **Run collection…**. In the runner window, click **Run**. It sends every request of the collection in order and lists each one's status, time and tests.

![The collection runner after a run of Users API, with the request's status, time and passed tests](../images/user-guide/getting-started-run.png)

See [Collection runner](collection-runner.md) for iterations and data files.

## Where to go next

- [Overview](index.md): a tour of the main window.
- [Authentication](authentication.md): tokens, OAuth 2.0 and the other auth types.
- [Git](git.md): history, branches and commits.
- [Collaboration server](collaboration.md): share a workspace with your team.
- [Command palette](command-palette.md): Ctrl+Shift+P runs any command.
