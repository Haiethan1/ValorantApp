# Daily Report CronJob

Runs `daily-report` at **11:00 UTC** in namespace `shamebot`, enqueuing today's daily report into the SQLite outbox on `bot-data-pvc` (`/data`) and exiting. This is the only sender for daily and act reports (the bot no longer sends them on its own timer). If the CronJob is suspended or missing, or the outbox is disabled, no report is sent and the `DailyReportOverdue` alert fires after 26 hours (where monitoring is installed).

## Install

```bash
kubectl apply -k deploy/k8s/cronjobs/daily-report
```

## Manual run

Only run after 11:00 UTC (the command refuses before 11:00 UTC):

```bash
kubectl -n shamebot create job --from=cronjob/daily-report daily-report-manual-1
kubectl -n shamebot logs -f job/daily-report-manual-1
```

## Image warning

An image from before this CronJob ignores the `daily-report` argument and starts a **second full bot** (double posts).

- Install the CronJob only after the release that adds it is published.
- The job always runs `:latest`. Before `main` is reverted to an older release, or while the bot is stopped (migration, restore), suspend it:

```bash
kubectl -n shamebot patch cronjob daily-report -p '{"spec":{"suspend":true}}'
```
