namespace Chain.FsMiddle

open Chain.Core
open Chain.CsMiddle

type Finder(store: Store) =
    member _.Find(id: int) : Order = store.Find id
