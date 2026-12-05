[<AutoOpen>]
module FryProxy.Extension.Operators

/// Returns the first element of a struct tuple.
let inline fstv (struct (first, _)) = first

/// Returns the second element of a struct tuple.
let inline sndv (struct (_, second)) = second