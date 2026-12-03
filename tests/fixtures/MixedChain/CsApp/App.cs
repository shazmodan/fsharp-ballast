using Chain.CsMiddle;
using Chain.FsMiddle;

namespace Chain.CsApp;

public class App { public int Run() => new Finder(new Store()).Find(1).Id; }
