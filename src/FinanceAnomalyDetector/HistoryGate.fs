namespace FinanceAnomalyDetector

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks

/// Analytics and detection hold one account's whole history in memory. Two
/// accounts may do so at a time and one account takes at most one of the two
/// places, so nobody can keep the others out. Waiting never blocks a thread:
/// the service has a small, fixed thread allowance.
module HistoryGate =
    let private places = new SemaphoreSlim(2, 2)
    let private accounts = ConcurrentDictionary<int, SemaphoreSlim>()

    /// Runs `work`, or returns None when no place becomes free within `wait`.
    let tryRun (userId: int) (wait: TimeSpan) (ct: CancellationToken) (work: unit -> Task<'T>) : Task<'T option> = task {
        let deadline = DateTime.UtcNow + wait
        let account = accounts.GetOrAdd(userId, fun _ -> new SemaphoreSlim(1, 1))
        let! first = account.WaitAsync(wait, ct)
        if not first then return None
        else
            try
                let left = deadline - DateTime.UtcNow
                let! second = places.WaitAsync((if left > TimeSpan.Zero then left else TimeSpan.Zero), ct)
                if not second then return None
                else
                    try
                        let! result = work ()
                        return Some result
                    finally places.Release() |> ignore
            finally account.Release() |> ignore
    }
