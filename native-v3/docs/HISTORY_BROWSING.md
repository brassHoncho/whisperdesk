# History browsing

History loads the newest 100 transcripts initially. **Load older results** appends
the next page, including when a search has more than 100 matches. **Refresh**,
changing the search, saving a transcript, deletion and existing data-refresh
operations restart the current search at its newest page. Copy and Delete remain
available on every loaded row.

The store uses a continuation bound to the exact normalized search and ordered by
stored `created_utc DESC, id DESC`. It retains the raw timestamp text, including
legacy formats. Deleting a page boundary does not shift an offset or skip its
successor. Results are a live view, not a database snapshot: refresh to see new
entries above the current page boundary.

Superseded searches and shutdown cancel their loads and cannot publish late
results. Concurrent requests for the next page are suppressed. A failed next-page
request keeps the displayed rows and cursor so it can be retried. Appending uses
the existing observable collection. History and unfinished-recording rows expose
readable labels instead of generated record member dumps.

Validation on September 19, 2026: 9 Core pagination tests and all 355 Windows
tests passed (including 6 pagination flow tests); Release App build passed with
zero warnings/errors and its compiled-XAML output guard. Sol reviewed the bounded
change without findings. Live pagination UI testing remains pending. The earlier
manual test builds at `ecfa5ed` were preserved and do not include this change.
