# Usage Guide

What to ask, which tools run and what comes back. Ask in your own words: the tool names are here so you can see what your assistant is doing.

- Installing or deploying? See the **[Setup & Deployment Guide](SETUP.md)**.
- Every tool, prompt and limit is in the **[Complete MCP Surface](MCP-SURFACE.md)**.

## Contents

- [Start of the day](#start-of-the-day)
- [Work a ticket](#work-a-ticket)
- [See the whole queue](#see-the-whole-queue)
- [Onboard a client](#onboard-a-client)
- [Schedule and log time](#schedule-and-log-time)
- [Quotes, orders and invoices](#quotes-orders-and-invoices)
- [Report with SQL](#report-with-sql)
- [Anything else in the API](#anything-else-in-the-api)
- [Work through webhook events](#work-through-webhook-events)
- [When a result needs attention](#when-a-result-needs-attention)

## Start of the day

> *"Run my_queue for today and tell me what's urgent."*

`my_queue` is one of 7 built-in prompts, which most clients list in a slash menu. It finds out who you are, then reads your open tickets, appointments and timesheet. It changes nothing.

| When you want to… | Prompt |
|---|---|
| Start your shift | `my_queue` |
| Triage a ticket | `triage_ticket` |
| Triage new webhook events | `triage_inbox` |
| Draft a customer reply | `draft_reply` |
| Hand a ticket over | `handoff_summary` |
| Prepare a client review | `client_health_check` |
| Turn a fix into an article | `draft_kb_article` |

## Work a ticket

> *"What's happening on ticket 1234?"*

`halopsa_get_ticket` and `halopsa_list_actions` read the ticket and its history.

> *"Add a private note that I've reset the VPN profile, 15 minutes."*

`halopsa_add_action` adds the note. It's hidden from the end user, sends no email and leaves the status alone.

> *"Draft a reply asking for a screenshot. Start from one of our canned texts."*

`halopsa_list_canned_texts` finds the template. Nothing is sent until you say so.

> *"Send that and set the ticket to waiting on the customer."*

`halopsa_list_lookups` finds the status, and `halopsa_add_action` runs with `send_email` and `new_status_id`. You're shown the email and asked before it is sent. The ticket is read back: if HaloPSA's workflow kept the old status, you're told.

> *"Is anything waiting for my approval?"*

`halopsa_list_ticket_approvals` lists them.

## See the whole queue

> *"How is the service desk looking?"*

`halopsa_ticket_summary` answers in one call:

```json
{
  "scope": "all open tickets you can see",
  "stale_days": 7,
  "totals": { "open": 42, "overdue": 6, "unassigned": 3, "stale": 9 },
  "by_client": [{ "name": "Example Corp", "open": 11, "overdue": 2, "unassigned": 0, "stale": 4 }]
}
```

It also counts by agent, team, priority and status. Then narrow down:

> *"Show me Example Corp's four stale ones."*

## Onboard a client

> *"Create a client called Example Corp in Springfield, main contact Alex Doe, alex@example.com."*

1. `halopsa_list_clients` checks it doesn't exist.
2. `halopsa_create_client` creates the client, its first site and the contact. HaloPSA's welcome email isn't sent.
3. `halopsa_update_site` adds the address.

> *"Add a second site, Branch, and create a user for Sam there."*

`halopsa_create_site`, then `halopsa_create_user`, which refuses a duplicate email address.

## Schedule and log time

> *"Book an onsite visit for ticket 1234 on Thursday from 9 to 11."*

`halopsa_create_appointment`. HaloPSA stores UTC, so set `HALOPSA_TIMEZONE` and your assistant converts from your local time.

> *"Cancel that appointment."*

`halopsa_delete_appointment` shows you the appointment and asks first.

## Quotes, orders and invoices

These tools appear when your HaloPSA role can see the records.

> *"Create a quote for Example Corp: two laptops at 1,200 each, valid until the end of January."*

`halopsa_list_items` finds the catalogue item, then `halopsa_create_quote` creates the quote. It isn't sent to the customer: review and send it in HaloPSA.

> *"Which sales orders for Example Corp still need invoicing?"*

`halopsa_list_sales_orders` with `needs_invoicing`.

> *"Which purchase orders are waiting for approval?"*

`halopsa_list_purchase_orders` with `awaiting_approval`, then `halopsa_get_purchase_order` for the lines.

> *"Is Example Corp over its contract hours this month?"*

`halopsa_get_contract_utilisation` compares hours used with hours included.

## Report with SQL

> *"Top 10 clients by tickets closed in the last 30 days."*

1. `halopsa_get_schema` or `halopsa_db_catalog` finds the tables and columns.
2. `halopsa_query` runs a read-only `SELECT`. Dates are UTC, and `ORDER BY` needs `TOP N`.

To run a report you've already built, ask for it by name: `halopsa_list_reports`, then `halopsa_run_report`.

## Anything else in the API

When no tool fits, your assistant can use any endpoint your HaloPSA version has:

1. `halopsa_api_search` finds the operation.
2. `halopsa_api_describe` shows its fields.
3. `halopsa_api_get` reads, or `halopsa_api_invoke` writes.

> *"Which holidays are set up for our agents?"*

Operations that send, process or approve something ask you first. Admin changes and deletes are off until the deployment turns them on. See the [write policy](MCP-SURFACE.md#raw-api-catalog-and-the-write-policy).

## Work through webhook events

With the [webhook receiver](../README.md#webhook-receiver) on:

> *"Work through new HaloPSA events."*

`halopsa_events_list` lists them, `halopsa_events_claim` takes one so nobody else does, and `halopsa_events_complete` closes it with a note. Run the same prompt on a schedule in your MCP client to handle events unattended.

## When a result needs attention

| The result says | It means |
|---|---|
| `status.applied: false` | HaloPSA's workflow didn't allow the status. Use the outcome that step expects |
| `success: false` with `read_back.not_applied` | The record was saved, but HaloPSA didn't keep those fields |
| `read_back.error` | The write went through, but reading it back failed. Check the record before trying again |
| `dry_run: true` | Nothing changed yet. Approve it, or repeat with the token |
| `failed (403)` | Your HaloPSA role or the API application doesn't allow it |
| `truncated` | The result was too big. Ask for fewer rows |
