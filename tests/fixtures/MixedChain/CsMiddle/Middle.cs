using Chain.Core;

namespace Chain.CsMiddle;

public class UsesRecord { public int Read(Order order) => order.Id; }

public class UsesModule { public object Read() => OrderModule.create(1); }

public class UsesUnionCase { public bool Read(object value) => value is Shape.Circle; }

public class UsesGenericUnionCase { public bool Read(object value) => value is Choice<int>.Chosen; }

public class UsesException { public bool Read(object value) => value is Rejected; }

public class Store : IStore { public Order Find(int id) => new(id); }
