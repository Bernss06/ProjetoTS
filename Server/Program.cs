using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.IO;
using System.Xml.Serialization;
using EI.SI;

namespace Server
{
    internal class Program
    {
        private const int Port = 1234; // Porto do servidor
        private static ConcurrentDictionary<int, TcpClient> clients = new ConcurrentDictionary<int, TcpClient>(); // Dicionário thread-safe para armazenar clientes conectados
        private static int nextClientId = 1;
        private static object idLock = new object(); // Lock para acesso seguro ao nextClientId
        private static ConcurrentDictionary<int, string> clientPublicKeys = new ConcurrentDictionary<int, string>(); // Dicionário thread-safe para armazenar chaves públicas dos clientes
        private static ConcurrentDictionary<int, byte[]> clientSymmetricKeys = new ConcurrentDictionary<int, byte[]>(); // Dicionário thread-safe para armazenar chaves simétricas dos clientes

        private static readonly string LogFilePath = "server_log.txt"; // Ficheiro de log do servidor

        private enum AuthState { None, Awaiting, Authenticated }

        private static TcpListener listener;
        private static volatile bool isRunning = true;

        static void Main(string[] args)
        {
            Log("/----------------------------\\");
            Log("| Chat Entre Clientes |");
            Log("\\----------------------------/");

            listener = new TcpListener(IPAddress.Any, Port);
            listener.Start();
            Log($"Server started on port {Port}.");

            // Handle Shutdown
            Console.CancelKeyPress += (sender, e) =>
            {
                Log("Ctrl+C pressed. Shutting down...");
                isRunning = false;
                listener.Stop();
                foreach (var kvp in clients)
                {
                    try { kvp.Value.Close(); } catch { }
                }
                e.Cancel = true;
            };

            // Main loop para aceitar conexões de clientes
            while (isRunning)
            {
                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    int clientId;
                    lock (idLock)
                    {
                        clientId = nextClientId++;
                    }
                    clients[clientId] = client;
                    Log($"Client {clientId} connected.");
                    Thread clientThread = new Thread(() => HandleClient(client, clientId));
                    clientThread.Start();
                }
                catch (SocketException)
                {
                    break;
                }
            }
            Log("Server shutdown complete.");
        }

        /// <summary>
        /// Lida com a comunicação com um cliente conectado utilizando o ProtocolSI.
        /// </summary>
        /// <param name="client">O TcpClient conectado.</param>
        /// <param name="clientId">O ID do cliente atribuído.</param>
        private static void HandleClient(TcpClient client, int clientId)
        {
            using (client)
            using (NetworkStream networkStream = client.GetStream())
            {
                ProtocolSI protocolSI = new ProtocolSI();
                AuthState authState = AuthState.None;
                string username = null;
                try
                {
                    while (true)
                    {
                        int bytesRead = networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                        if (bytesRead == 0) {
                            Log($"Client {clientId} disconnected (0 bytes lidos).");
                            break; // Client disconnected
                        }
                        var cmdType = protocolSI.GetCmdType();
                        Log($"Client {clientId} sent command: {cmdType}");

                        if (cmdType == ProtocolSICmdType.USER_OPTION_2) // Registro
                        {
                            string[] parts = protocolSI.GetStringFromData().Split(':');
                            Log($"Client {clientId} registration attempt for username '{(parts.Length > 0 ? parts[0] : "<invalid>")}'.");
                            if (parts.Length == 2 && UserManager.Register(parts[0], parts[1])) // Sucesso no registro
                            {
                                Log($"Client {clientId} registration successful for username '{parts[0]}'.");
                                byte[] packet = protocolSI.Make(ProtocolSICmdType.DATA, "REGISTERED");
                                networkStream.Write(packet, 0, packet.Length);
                                networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                            }
                            else // Erro no registro
                            {
                                Log($"Client {clientId} registration failed for username '{(parts.Length > 0 ? parts[0] : "<invalid>")}'.");
                                byte[] packet = protocolSI.Make(ProtocolSICmdType.DATA, "REGISTER_FAIL");
                                networkStream.Write(packet, 0, packet.Length);
                                networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                            }
                        }
                        else if (cmdType == ProtocolSICmdType.USER_OPTION_3) // Login
                        {
                            string[] parts = protocolSI.GetStringFromData().Split(':');
                            Log($"Client {clientId} login attempt for username '{(parts.Length > 0 ? parts[0] : "<invalid>")}'.");
                            if (parts.Length == 2 && UserManager.Authenticate(parts[0], parts[1])) // Sucesso no Login
                            {
                                username = parts[0];
                                authState = AuthState.Authenticated;
                                Log($"Client {clientId} login successful for username '{username}'.");
                                byte[] packet = protocolSI.Make(ProtocolSICmdType.DATA, "LOGIN_OK");
                                networkStream.Write(packet, 0, packet.Length);
                                networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                            }
                            else // Erro no Login
                            {
                                Log($"Client {clientId} login failed for username '{(parts.Length > 0 ? parts[0] : "<invalid>")}'.");
                                byte[] packet = protocolSI.Make(ProtocolSICmdType.DATA, "LOGIN_FAIL");
                                networkStream.Write(packet, 0, packet.Length);
                                networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                            }
                        }
                        else if (authState == AuthState.Authenticated && cmdType == ProtocolSICmdType.PUBLIC_KEY) // Chave Pública
                        {
                            string publicKeyXml = Encoding.UTF8.GetString(protocolSI.GetData());
                            clientPublicKeys[clientId] = publicKeyXml;
                            Log($"Client {clientId} public key received and stored.");
                            using (Aes aes = Aes.Create())
                            {
                                aes.KeySize = 256;
                                aes.GenerateKey();
                                byte[] symKey = aes.Key;
                                clientSymmetricKeys[clientId] = symKey;
                                Log($"Symmetric key generated for client {clientId}.");
                                using (RSACryptoServiceProvider rsa = new RSACryptoServiceProvider())
                                {
                                    rsa.FromXmlString(publicKeyXml);
                                    byte[] encryptedKey = rsa.Encrypt(symKey, false);
                                    byte[] packet = protocolSI.Make(ProtocolSICmdType.SECRET_KEY, encryptedKey);
                                    networkStream.Write(packet, 0, packet.Length);
                                    networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                                    Log($"Encrypted symmetric key sent to client {clientId}.");
                                }
                            }
                        }
                        else if (authState == AuthState.Authenticated && cmdType == ProtocolSICmdType.SYM_CIPHER_DATA) // Mensagem Encriptada
                        {
                            if (!clientSymmetricKeys.TryGetValue(clientId, out var symKey))
                            {
                                Log($"No symmetric key found for client {clientId}.");
                                continue;
                            }
                            string receivedMsg = DecryptWithAes(protocolSI.GetData(), symKey);
                            Log($"Encrypted message received from client {clientId}: {receivedMsg}");
                            string broadcastMsg = $"Client {clientId}{(username != null ? " (" + username + ")" : "")}: {receivedMsg}";
                            BroadcastEncryptedMessage(broadcastMsg, clientId);
                        }
                        else if (authState == AuthState.Authenticated && cmdType == ProtocolSICmdType.DATA) // Mensagem Simples
                        {
                            string receivedMsg = protocolSI.GetStringFromData();
                            Log($"Plain message received from client {clientId}: {receivedMsg}");
                            string broadcastMsg = $"Client {clientId}{(username != null ? " (" + username + ")" : "")}: {receivedMsg}";
                            BroadcastMessage(broadcastMsg, clientId);
                        }
                        else if (authState == AuthState.Authenticated && cmdType == ProtocolSICmdType.USER_OPTION_1) // Mensagem de Boas-Vindas do Servidor
                        {
                            string response = $"Welcome! Your Client ID is {clientId}";
                            byte[] packet = protocolSI.Make(ProtocolSICmdType.DATA, response);
                            networkStream.Write(packet, 0, packet.Length);
                            networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                            Log($"Welcome message sent to client {clientId}.");
                        }
                        else if (authState == AuthState.Authenticated && cmdType == ProtocolSICmdType.DIGITAL_SIGNATURE) // Mensagem Encriptada e com Assinatura Digital
                        {
                            // Armazena a assinatura digital recebida
                            byte[] signature = protocolSI.GetData();
                            Log($"Received signature from client {clientId}. Length: {signature.Length}");

                            // Espera pelo EOF após a assinatura
                            while (true)
                            {
                                networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                                if (protocolSI.GetCmdType() == ProtocolSICmdType.EOF)
                                    break;
                            }
                            Log($"Received signature EOF from client {clientId}");

                            // Espera pela mensagem encriptada
                            networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                            if (protocolSI.GetCmdType() == ProtocolSICmdType.SYM_CIPHER_DATA)
                            {
                                if (!clientSymmetricKeys.TryGetValue(clientId, out var symKey))
                                {
                                    Log($"No symmetric key found for client {clientId}.");
                                    continue;
                                }

                                // Desencriptar a mensagem recebida
                                string receivedMsg = DecryptWithAes(protocolSI.GetData(), symKey);
                                Log($"Decrypted message from client {clientId}: {receivedMsg}");

                                // Espera pelo EOF após a mensagem
                                while (true)
                                {
                                    networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                                    if (protocolSI.GetCmdType() == ProtocolSICmdType.EOF)
                                        break;
                                }
                                Log($"Received message EOF from client {clientId}");

                                // Verifica a assinatura digital
                                byte[] messageBytes = Encoding.UTF8.GetBytes(receivedMsg);
                                using (RSACryptoServiceProvider rsa = new RSACryptoServiceProvider())
                                {
                                    rsa.FromXmlString(clientPublicKeys[clientId]);
                                    using (var sha256 = SHA256.Create())
                                    {
                                        bool isValid = rsa.VerifyData(messageBytes, sha256, signature);
                                        if (isValid)
                                        {
                                            Log($"Valid signature from client {clientId}");
                                            string broadcastMsg = $"Client {clientId}{(username != null ? " (" + username + ")" : "")}: {receivedMsg}";
                                            //BroadcastEncryptedMessage(broadcastMsg, clientId);
                                            BroadcastEncryptedSignedMessage(broadcastMsg, clientId, signature, clientPublicKeys[clientId]);
                                        }
                                        else
                                        {
                                            Log($"Invalid signature from client {clientId}! Message rejected.");
                                        }
                                    }
                                }
                            }
                            else
                            {
                                Log($"Received unexpected packet type {protocolSI.GetCmdType()}.");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log($"Error with client {clientId}: {ex.Message}");
                }
            }
            // Cleanup depois que o cliente desconecta
            clients.TryRemove(clientId, out _);
            clientSymmetricKeys.TryRemove(clientId, out _);
            clientPublicKeys.TryRemove(clientId, out _);
            Log($"Client {clientId} fully disconnected and keys removed.");
        }

        /// <summary>
        /// Broadcast a uma mensagem simples para todos os clientes conectados, exceto o remetente.
        /// </summary>
        private static void BroadcastMessage(string message, int senderId)
        {
            foreach (var kvp in clients)
            {
                int clientId = kvp.Key;
                TcpClient client = kvp.Value;
                if (clientId == senderId) continue; // Não enviar para o remetente
                try
                {
                    NetworkStream ns = client.GetStream();
                    ProtocolSI protocolSI = new ProtocolSI();
                    byte[] packet = protocolSI.Make(ProtocolSICmdType.DATA, message);
                    ns.Write(packet, 0, packet.Length);
                    byte[] eof = protocolSI.Make(ProtocolSICmdType.EOF);
                    ns.Write(eof, 0, eof.Length);
                    Log($"Broadcasted plain message to client {clientId}.");
                }
                catch (Exception ex)
                {
                    Log($"Failed to broadcast plain message to client {clientId}: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Broadcast uma mensagem encriptada para todos os clientes conectados, exceto o remetente.
        /// </summary>
        private static void BroadcastEncryptedMessage(string message, int senderId)
        {
            foreach (var kvp in clients)
            {
                int clientId = kvp.Key;
                TcpClient client = kvp.Value;
                if (clientId == senderId) continue; // Não enviar para o remetente
                if (!clientSymmetricKeys.TryGetValue(clientId, out var symKey)) continue;
                try
                {
                    NetworkStream ns = client.GetStream();
                    ProtocolSI protocolSI = new ProtocolSI();
                    byte[] encryptedMsg = EncryptWithAes(message, symKey);
                    byte[] packet = protocolSI.Make(ProtocolSICmdType.SYM_CIPHER_DATA, encryptedMsg);
                    ns.Write(packet, 0, packet.Length);
                    byte[] eof = protocolSI.Make(ProtocolSICmdType.EOF);
                    ns.Write(eof, 0, eof.Length);
                    Log($"Broadcasted encrypted message to client {clientId}.");
                }
                catch (Exception ex)
                {
                    Log($"Failed to broadcast encrypted message to client {clientId}: {ex.Message}");
                }
            }
        }


        /// <summary>
        /// Broadcast uma mensagem encriptada e assinada para todos os clientes conectados, exceto o remetente.
        /// </summary>
        private static void BroadcastEncryptedSignedMessage(string message, int senderId, byte[] signature, string publicKey)
        {
            foreach (var kvp in clients)
            {
                int clientId = kvp.Key;
                TcpClient client = kvp.Value;
                if (clientId == senderId) continue; // Não enviar para o remetente
                if (!clientSymmetricKeys.TryGetValue(clientId, out var symKey)) continue;
                try
                {
                    NetworkStream networkStream = client.GetStream();
                    ProtocolSI protocolSI = new ProtocolSI();

                    // Enviar a assinatura para o cliente
                    byte[] signaturePacket = protocolSI.Make(ProtocolSICmdType.DIGITAL_SIGNATURE, signature);
                    networkStream.Write(signaturePacket, 0, signaturePacket.Length);
                    networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                    Log($"Broadcasted Signature to client {clientId}. Length: {signature.Length}");

                    Thread.Sleep(200);

                    // Enviar a chave publica para o cliente
                    byte[] publicKeyPacket = protocolSI.Make(ProtocolSICmdType.PUBLIC_KEY, publicKey);
                    networkStream.Write(publicKeyPacket, 0, publicKeyPacket.Length);
                    networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                    Log($"Broadcasted Public Key to client {clientId}. Length: {publicKey.Length}");

                    Thread.Sleep(200);

                    // Encriptar a mensagem com a chave simétrica AES e enviar para o cliente
                    byte[] encryptedMsg = EncryptWithAes(message, symKey);
                    byte[] dataPacket = protocolSI.Make(ProtocolSICmdType.SYM_CIPHER_DATA, encryptedMsg);
                    networkStream.Write(dataPacket, 0, dataPacket.Length);
                    networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                    Log($"Broadcasted Encrypted message to client {clientId}");

                }
                catch (Exception ex)
                {
                    Log($"Failed to broadcast encrypted message to client {clientId}: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Encripta uma string com AES usando a chave fornecida.
        /// </summary>
        private static byte[] EncryptWithAes(string plainText, byte[] key)
        {
            using (Aes aes = Aes.Create())
            {
                aes.Key = key;
                aes.GenerateIV();
                using (var ms = new MemoryStream())
                {
                    ms.Write(aes.IV, 0, aes.IV.Length); // prepend IV
                    using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
                    using (var sw = new StreamWriter(cs))
                    {
                        sw.Write(plainText);
                    }
                    return ms.ToArray();
                }
            }
        }

        /// <summary>
        /// Desencripta um array de bytes com AES usando a chave fornecida.
        /// </summary>
        private static string DecryptWithAes(byte[] cipherData, byte[] key)
        {
            using (Aes aes = Aes.Create())
            {
                aes.Key = key;
                byte[] iv = new byte[aes.BlockSize / 8];
                Array.Copy(cipherData, 0, iv, 0, iv.Length);
                aes.IV = iv;
                using (var ms = new MemoryStream(cipherData, iv.Length, cipherData.Length - iv.Length))
                using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read))
                using (var sr = new StreamReader(cs))
                {
                    return sr.ReadToEnd();
                }
            }
        }

        /// <summary>
        /// Escreve uma mensagem de log no console e no ficheiro de log.
        /// </summary>
        private static void Log(string message)
        {
            string logLine = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
            Console.WriteLine(logLine);
            try
            {
                File.AppendAllText(LogFilePath, logLine + Environment.NewLine);
            }
            catch { /* Ignorar erros de escrita no ficheiro */ }
        }
    }

    /// <summary>
    /// Representa um utilizador com nome de utilizador, salt e hash da password.
    /// </summary>
    public class User
    {
        public string Username { get; set; }
        public string Salt { get; set; }
        public string PasswordHash { get; set; }
    }

    /// <summary>
    /// Gere os utilizadores, incluindo o registro e autenticação.
    /// </summary>
    public static class UserManager
    {
        private static readonly Dictionary<string, User> users = new Dictionary<string, User>();
        private static readonly object userLock = new object();
        private static readonly string UserFilePath = "users.xml";

        static UserManager()
        {
            LoadUsersFromFile();
        }

        /// <summary>
        /// Registra um novo utilizador com nome de utilizador e password.
        /// </summary>
        public static bool Register(string username, string password)
        {
            lock (userLock)
            {
                if (users.ContainsKey(username))
                    return false;
                string salt = GenerateSalt();
                string hash = HashPassword(password, salt);
                users[username] = new User { Username = username, Salt = salt, PasswordHash = hash };
                SaveUsersToFile();
                return true;
            }
        }

        /// <summary>
        /// Autentica um utilizador com nome de utilizador e password.
        /// </summary>
        public static bool Authenticate(string username, string password)
        {
            lock (userLock)
            {
                if (!users.ContainsKey(username))
                    return false;
                var user = users[username];
                string hash = HashPassword(password, user.Salt);
                return hash == user.PasswordHash;
            }
        }


        /// <summary>
        /// Carrega os utilizadores do ficheiro XML.
        /// </summary>
        private static void LoadUsersFromFile()
        {
            if (!File.Exists(UserFilePath))
                return;
            try
            {
                XmlSerializer serializer = new XmlSerializer(typeof(List<User>));
                using (FileStream fs = new FileStream(UserFilePath, FileMode.Open))
                {
                    var userList = (List<User>)serializer.Deserialize(fs);
                    users.Clear();
                    foreach (var user in userList)
                    {
                        users[user.Username] = user;
                    }
                }
            }
            catch { /* Ignorar erros, começar com a lista vazia */ }
        }

        /// <summary>
        /// Guarda os utilizadores no ficheiro XML.
        /// </summary>
        private static void SaveUsersToFile()
        {
            try
            {
                XmlSerializer serializer = new XmlSerializer(typeof(List<User>));
                using (FileStream fs = new FileStream(UserFilePath, FileMode.Create))
                {
                    serializer.Serialize(fs, new List<User>(users.Values));
                }
            }
            catch { /* Ignorar erros ao guardar ficheiro */ }
        }


        /// <summary>
        /// Gera um salt aleatório para uso na hash da password.
        /// </summary>
        private static string GenerateSalt()
        {
            byte[] saltBytes = new byte[16];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(saltBytes);
            }
            return Convert.ToBase64String(saltBytes);
        }

        /// <summary>
        /// Hasheia a password usando o salt fornecido.
        /// </summary>
        private static string HashPassword(string password, string salt)
        {
            using (var sha256 = SHA256.Create())
            {
                byte[] input = Encoding.UTF8.GetBytes(password + salt);
                byte[] hash = sha256.ComputeHash(input);
                return Convert.ToBase64String(hash);
            }
        }
    }
}
