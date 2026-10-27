# GraphQL

A GraphQL request is an HTTP request whose body is a GraphQL query plus optional variables. It uses the same editor as [HTTP requests](http-requests.md): breadcrumb, URL, Params, Headers, Auth, Scripts, Settings, Examples and the response pane all work the same way.

## Creating a GraphQL request

Use **File > New > GraphQL request**, the arrow next to the toolbar's **New**, or **New > GraphQL request** in a collection or folder's context menu. The request starts with the `GraphQL` body type and the POST method, and shows a `GQL` badge in the sidebar and on its tab.

Any HTTP request can also send GraphQL: choose `GraphQL` as its body type.

## The editor

The **Body** tab shows two editors side by side (drag the splitter between them to resize):

| Editor | Contents |
|---|---|
| **Query** | The GraphQL document (a query or mutation). |
| **Variables (JSON)** | A JSON object with the operation's variables. Leave it empty when there are none. |

**Beautify** (Ctrl+Alt+F) and **Minify** reformat the variables JSON. The variables are checked for JSON errors as you type, with an error bar that jumps to the problem when clicked.

`{{variables}}` work in both editors, in the URL, headers and auth, and are resolved when the request is sent.

## What is sent

GraphQL requests are always sent as `POST`, whatever the method box says. The body is a JSON document:

```json
{
  "query": "query ($id: ID!) { user(id: $id) { name } }",
  "variables": { "id": "42" }
}
```

with `Content-Type: application/json`. `query` is the query editor's text and `variables` is the parsed variables JSON, or `null` when the variables editor is empty. If the variables aren't valid JSON, the send fails with the parser's error.

Headers, auth, cookies, scripts, prompts and app-wide request options apply exactly as for HTTP requests.

## Responses

The response appears in the normal response pane, with JSON formatting, filtering and history. See [Response viewer](responses.md).

## Code snippets

Code snippets for a GraphQL request send the same POST with the JSON body. See [Code snippets](code-snippets.md).
