string bindAddress = args.FirstOrDefault() ?? "127.0.0.1";
int port = args.Length > 1 && int.TryParse(args[1], out int parsedPort) ? parsedPort : 5050;

using var store = new Store();
await new TcpServer(store, new FileTransferServer()).RunAsync(bindAddress, port);
