namespace FryProxy

open System.Threading.Tasks

/// Represents an error raised by a pipe-reader operation and retains the underlying exception.
exception ReaderError of exn

module ReadError =

    /// Converts failures from a ValueTask into ReaderError exceptions.
    /// <param name="t">The asynchronous operation to wrap.</param>
    let valueTask t = ValueTask.catchWith (ReaderError >> raise) t

    /// Converts failures from a Task into ReaderError exceptions.
    /// <param name="t">The asynchronous operation to wrap.</param>
    let task t = Task.catchWith (ReaderError >> raise) t
