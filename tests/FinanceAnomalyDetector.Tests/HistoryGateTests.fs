module HistoryGateTests

open System
open System.Threading
open System.Threading.Tasks
open Xunit
open FinanceAnomalyDetector

let private none = CancellationToken.None

[<Fact>]
let ``one account cannot occupy both places`` () = task {
    let release = TaskCompletionSource<int>()
    let held = [ for _ in 1..5 -> HistoryGate.tryRun 9001 (TimeSpan.FromSeconds 5.0) none (fun () -> release.Task) ]
    // Another account still gets in at once while the first one queues behind itself.
    let! other = HistoryGate.tryRun 9002 (TimeSpan.FromSeconds 2.0) none (fun () -> Task.FromResult 7)
    Assert.Equal(Some 7, other)
    release.SetResult 1
    let! results = Task.WhenAll held
    Assert.All(results, fun r -> Assert.Equal(Some 1, r))
}

[<Fact>]
let ``a request that waits too long is refused and a failure frees the place`` () = task {
    let release = TaskCompletionSource<int>()
    let held = HistoryGate.tryRun 9003 (TimeSpan.FromSeconds 5.0) none (fun () -> release.Task)
    let! refused = HistoryGate.tryRun 9003 (TimeSpan.FromMilliseconds 50.0) none (fun () -> Task.FromResult 1)
    Assert.Equal(None, refused)
    release.SetException(InvalidOperationException "boom")
    let! _ = Assert.ThrowsAsync<InvalidOperationException>(fun () -> held :> Task)
    let! after = HistoryGate.tryRun 9003 (TimeSpan.FromSeconds 2.0) none (fun () -> Task.FromResult 2)
    Assert.Equal(Some 2, after)
}
