using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using EI.SI;

namespace Client
{
    public partial class FormClient : Form
    {
        private readonly bool __debug__ = false;
        private TcpClient tcpClient;
        private NetworkStream networkStream;
        private ProtocolSI protocolSI;
        private int clientId = -1;
        private bool isAuthenticated = false;
        private RSACryptoServiceProvider rsa;
        private byte[] symmetricKey;
        private bool isLatestMessageValid = false;

        public FormClient()
        {
            InitializeComponent();
            protocolSI = new ProtocolSI();
            btnConnect.Click += BtnConnect_Click;
            enviar_bt_TP.Click += BtnSend_Click;
            btnRegister.Click += BtnRegister_Click;
            btnLogin.Click += BtnLogin_Click;
            btnDisconnect.Click += BtnDisconnect_Click;
            txtMessage.KeyDown += txtMessage_KeyDown;
            btnDisconnect.Visible = false;
            btnDisconnect.Enabled = false;
            btnConnect.Visible = true;
            btnConnect.Enabled = true;
            verificar_bt_TP.Click += BtnVerificar_Click;
        }

        /// <summary>
        /// Controla o botão de ligação. Conecta ao servidor.
        /// </summary>
        private void BtnConnect_Click(object sender, EventArgs e)
        {
            try
            {
                string ip = txtIP.Text.Trim();
                int port = int.Parse(txtPort.Text.Trim());
                tcpClient = new TcpClient();
                tcpClient.Connect(ip, port);
                networkStream = tcpClient.GetStream();
                txtMessages.AppendText($"Conectado ao Servidor.{Environment.NewLine}");
                isAuthenticated = false;
                clientId = -1;
                btnConnect.Visible = false;
                btnConnect.Enabled = false;
                btnDisconnect.Visible = true;
                btnDisconnect.Enabled = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Erro de conexão: {ex.Message}");
            }
        }

        /// <summary>
        /// Controla o botão de registo. Envia os dados de registo para o servidor.
        /// </summary>
        private void BtnRegister_Click(object sender, EventArgs e)
        {
            if (networkStream == null || !tcpClient.Connected)
            {
                MessageBox.Show("Não conectado ao Servidor.");
                return;
            }
            string username = txtUsername.Text.Trim();
            string password = txtPassword.Text.Trim();
            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
            {
                MessageBox.Show("Username e password necessários.");
                return;
            }
            string data = $"{username}:{password}";
            byte[] regPacket = protocolSI.Make(ProtocolSICmdType.USER_OPTION_2, data);
            networkStream.Write(regPacket, 0, regPacket.Length);
            // Receber resposta
            string textAux = ReceiveSimpleResponse();
            txtMessages.AppendText($"Server: {textAux}{Environment.NewLine}");
            if (textAux == "REGISTERED")
            {
                MessageBox.Show("Registro bem-sucedido.");
            }
            else
            {
                MessageBox.Show("Registro falhou. O nome de utilizador pode já existir.");
            }
        }

        /// <summary>
        /// Controla o botão de login. Envia os dados de login para o servidor e, se bem sucedido, solicita o ID do cliente e começa a ouvir mensagens.
        /// </summary>
        private void BtnLogin_Click(object sender, EventArgs e)
        {
            if (networkStream == null || !tcpClient.Connected)
            {
                MessageBox.Show("Não conectado ao Servidor.");
                return;
            }
            string username = txtUsername.Text.Trim();
            string password = txtPassword.Text.Trim();
            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
            {
                MessageBox.Show("Username e password necessários.");
                return;
            }
            string data = $"{username}:{password}";
            byte[] loginPacket = protocolSI.Make(ProtocolSICmdType.USER_OPTION_3, data);
            networkStream.Write(loginPacket, 0, loginPacket.Length);
            // Receber resposta
            string textAux = ReceiveSimpleResponse();
            txtMessages.AppendText($"Server: {textAux}{Environment.NewLine}");
            if (textAux == "LOGIN_OK")
            {
                isAuthenticated = true;
                // Gera par de chaves RSA
                rsa = new RSACryptoServiceProvider(2048);
                // Enviar a chave pública para o servidor
                byte[] publicKeyBytes = Encoding.UTF8.GetBytes(rsa.ToXmlString(false));
                byte[] pubKeyPacket = protocolSI.Make(ProtocolSICmdType.PUBLIC_KEY, publicKeyBytes);
                networkStream.Write(pubKeyPacket, 0, pubKeyPacket.Length);
                // Receber a chave simétrica do servidor
                symmetricKey = ReceiveSymmetricKey();
                // Enviar USER_OPTION_1
                byte[] opt1 = protocolSI.Make(ProtocolSICmdType.USER_OPTION_1);
                networkStream.Write(opt1, 0, opt1.Length);
                // Receber mensagem de boas-vindas e ID do cliente
                string welcome = ReceiveSimpleResponse();
                txtMessages.AppendText($"Server: {welcome}{Environment.NewLine}");
                var idStr = welcome.Split(new string[] { "Client ID is " }, StringSplitOptions.None);
                if (idStr.Length > 1 && int.TryParse(idStr[1], out int id))
                {
                    clientId = id;
                }
                // Ouvir mensagens do servidor
                Task.Run(() => ListenForMessages());
            }
            else
            {
                isAuthenticated = false;
            }
        }

        /// <summary>
        /// Controla o botão de envio. Envia a mensagem presente na Text Box txtMessage para o servidor.
        /// </summary>
        private void BtnSend_Click(object sender, EventArgs e)
        {
            // Verificar se está conectado e autenticado
            if (networkStream == null || !tcpClient.Connected)
            {
                MessageBox.Show("Não conectado ao Servidor.");
                return;
            }
            if (!isAuthenticated)
            {
                MessageBox.Show("É necessário ter sessão iniciada para enviar mensagens.");
                return;
            }
            // Verificar se a mensagem não está vazia
            string message = txtMessage.Text.Trim();
            if (string.IsNullOrEmpty(message)) return;

            try
            {
                // 1. Assinar a mensagem com a chave privada RSA
                byte[] messageBytes = Encoding.UTF8.GetBytes(message);
                byte[] signature;
                using (var sha256 = SHA256.Create())
                {
                    signature = rsa.SignData(messageBytes, sha256);
                }
                /* [DEBUG] */ if (__debug__) { txtMessages.AppendText($"[DEBUG] Message signed. Signature length: {signature.Length}{Environment.NewLine}"); }

                // 2. Enviar a assinatura para o servidor
                byte[] signaturePacket = protocolSI.Make(ProtocolSICmdType.DIGITAL_SIGNATURE, signature);
                networkStream.Write(signaturePacket, 0, signaturePacket.Length);
                networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                /* [DEBUG] */ if (__debug__) { txtMessages.AppendText($"[DEBUG] Signature sent{Environment.NewLine}"); }

                Thread.Sleep(100);

                // 3. Encriptar a mensagem com a chave simétrica AES e enviar para o servidor
                byte[] encryptedMsg = EncryptWithAes(message, symmetricKey);
                byte[] dataPacket = protocolSI.Make(ProtocolSICmdType.SYM_CIPHER_DATA, encryptedMsg);
                networkStream.Write(dataPacket, 0, dataPacket.Length);
                networkStream.Write(protocolSI.Make(ProtocolSICmdType.EOF), 0, protocolSI.Make(ProtocolSICmdType.EOF).Length);
                /* [DEBUG] */ if (__debug__) { txtMessages.AppendText($"[DEBUG] Encrypted message sent{Environment.NewLine}"); }

                // 4. Atualizar a interface com a mensagem enviada
                txtMessages.AppendText($"Me: {message}{Environment.NewLine}");
                txtMessage.Clear();
            }
            catch (Exception ex)
            {
                txtMessages.AppendText($"[ERROR] Erro ao enviar mensagem: {ex.Message}{Environment.NewLine}");
            }
        }

        /// <summary>
        /// Permitir que o utilizador envie mensagens pressionando Enter na TextBox txtMessage.
        /// </summary>
        private void txtMessage_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                BtnSend_Click(sender, EventArgs.Empty);
                e.SuppressKeyPress = true; // Prevent ding sound and new line
            }
        }

        /// <summary>
        /// Controla o botão de desconexão, desconexão do servidor e limpar o estado do cliente.
        /// </summary>
        private void BtnDisconnect_Click(object sender, EventArgs e)
        {
            try
            {
                if (networkStream != null)
                    networkStream.Close();
                if (tcpClient != null)
                    tcpClient.Close();
                isAuthenticated = false;
                clientId = -1;
                txtMessages.AppendText($"Disconectado do servidor.{Environment.NewLine}");
                btnConnect.Visible = true;
                btnConnect.Enabled = true;
                btnDisconnect.Visible = false;
                btnDisconnect.Enabled = false;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Erro ao desconectar: {ex.Message}");
            }
        }

        /// <summary>
        /// Ouve as mensagens de broadcast do servidor e mostra-as na interface.
        /// </summary>
        private void ListenForMessages()
        {
            try
            {
                while (tcpClient != null && tcpClient.Connected)
                {
                    networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                    /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"[DEBUG-LFM] {protocolSI.GetCmdType()}{Environment.NewLine}"); }); }
                    if (protocolSI.GetCmdType() == ProtocolSICmdType.DIGITAL_SIGNATURE) // Mensagem encriptada com AES com assinatura digital
                    {
                        // Recebe a assinatura digital
                        byte[] signature = protocolSI.GetData();
                        /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"Received signature from server. Length: {signature.Length}{Environment.NewLine}"); }); };

                        // Espera pelo EOF após a assinatura
                        while (true)
                        {
                            networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                            if (protocolSI.GetCmdType() == ProtocolSICmdType.EOF)
                                break;
                        }
                        /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"Received signature EOF from server{Environment.NewLine}"); }); };

                        // Recebe a chave publica
                        networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                        if (protocolSI.GetCmdType() == ProtocolSICmdType.PUBLIC_KEY)
                        {
                            byte[] publicKey = protocolSI.GetData();
                            /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"[DEBUG] Received public key from server. Length: {publicKey.Length}{Environment.NewLine}"); }); };

                            string xml = Encoding.UTF8.GetString(publicKey);
                            /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"[DEBUG] {xml}{Environment.NewLine}"); }); };

                            // Espera pelo EOF após a chave publica
                            while (true)
                            {
                                networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                                if (protocolSI.GetCmdType() == ProtocolSICmdType.EOF)
                                    break;
                            }
                            /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"[DEBUG] Received signature EOF from server{Environment.NewLine}"); }); };

                            // Espera pela mensagem encriptada
                            networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                            if (protocolSI.GetCmdType() == ProtocolSICmdType.SYM_CIPHER_DATA)
                            {
                                // Desencriptar a mensagem recebida
                                string receivedMsg = DecryptWithAes(protocolSI.GetData(), symmetricKey);
                                /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"[DEBUG] Decrypted message from server: {receivedMsg}{Environment.NewLine}"); }); };
                                Invoke((MethodInvoker)delegate
                                {
                                    txtMessages.AppendText($"{receivedMsg}{Environment.NewLine}");
                                });

                                // Espera pelo EOF após a mensagem
                                while (true)
                                {
                                    networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                                    if (protocolSI.GetCmdType() == ProtocolSICmdType.EOF)
                                        break;
                                }
                                /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"[DEBUG] Received message EOF from server{Environment.NewLine}"); }); };

                                // Verifica a assinatura digital
                                // receivedMsg is the broadcasted string received, e.g., "Client 1 (User): Hello world, get the actual original message from it, so we can actually verify it's signature."
                                int idx = receivedMsg.IndexOf(": ");
                                string originalMsg = (idx >= 0 && idx + 2 < receivedMsg.Length) ? receivedMsg.Substring(idx + 2) : receivedMsg;
                                byte[] messageBytes = Encoding.UTF8.GetBytes(originalMsg);
                                using (RSACryptoServiceProvider _rsa = new RSACryptoServiceProvider())
                                {
                                    string publicKeyXml = Encoding.UTF8.GetString(publicKey);
                                    _rsa.FromXmlString(publicKeyXml);
                                    using (var sha256 = SHA256.Create())
                                    {
                                        bool isValid = _rsa.VerifyData(messageBytes, sha256, signature);
                                        isLatestMessageValid = isValid; // Atualiza o estado da última mensagem
                                        if (isValid)
                                        {
                                            /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"[DEBUG] Message signature is Valid{Environment.NewLine}"); }); };
                                        }
                                        else
                                        {
                                            /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"[DEBUG] Message signature is invalid{Environment.NewLine}"); }); };
                                        }
                                    }
                                }
                            }
                        
                        }
                        else if (protocolSI.GetCmdType() == ProtocolSICmdType.SYM_CIPHER_DATA) // Mensagem encriptada com AES
                        {
                            string msg = DecryptWithAes(protocolSI.GetData(), symmetricKey);
                            Invoke((MethodInvoker)delegate
                            {
                                txtMessages.AppendText($"{msg}{Environment.NewLine}");
                            });
                        }
                        else if (protocolSI.GetCmdType() == ProtocolSICmdType.DATA) // Mensagem simples
                        {
                            string msg = protocolSI.GetStringFromData();
                            Invoke((MethodInvoker)delegate
                            {
                                txtMessages.AppendText($"{msg}{Environment.NewLine}");
                            });
                        }
                        else if (protocolSI.GetCmdType() == ProtocolSICmdType.EOF)
                        {
                            // Ignorar EOF na broadcast
                            continue;
                        }
                    }
                }
            }
            catch { /* Ignorar erros na desconexão */ }
        }

        /// <summary>
        /// Receber uma resposta simples do servidor do tipo DATA/EOF.
        /// </summary>
        private string ReceiveSimpleResponse()
        {
            string textAux = "";
            while (true)
            {
                networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"[DEBUG-RSR] {protocolSI.GetCmdType()}{Environment.NewLine}"); }); }
                if (protocolSI.GetCmdType() == ProtocolSICmdType.EOF)
                {
                    break;
                }
                else if (protocolSI.GetCmdType() == ProtocolSICmdType.DATA)
                {
                    textAux += protocolSI.GetStringFromData();
                }
            }
            return textAux;
        }

        /// <summary>
        /// Recebe a chave simétrica do servidor, que foi encriptada com a chave pública RSA do cliente.
        /// </summary>
        private byte[] ReceiveSymmetricKey()
        {
            byte[] bytes = null;
            while (true)
            {
                networkStream.Read(protocolSI.Buffer, 0, protocolSI.Buffer.Length);
                /* [DEBUG] */ if (__debug__) { Invoke((MethodInvoker)delegate { txtMessages.AppendText($"[DEBUG-RSK] {protocolSI.GetCmdType()}{Environment.NewLine}"); }); }
                if (protocolSI.GetCmdType() == ProtocolSICmdType.SECRET_KEY)
                {
                    byte[] encryptedKey = protocolSI.GetData();
                    bytes = rsa.Decrypt(encryptedKey, false);
                }
                else if (protocolSI.GetCmdType() == ProtocolSICmdType.EOF)
                {
                    break;
                }
            }
            return bytes;
        }

        /// <summary>
        /// Enncripta uma string com AES usando a chave fornecida.
        /// </summary>
        private byte[] EncryptWithAes(string plainText, byte[] key)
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
        /// Desencripta os dados encriptados com AES usando a chave fornecida.
        /// </summary>
        private string DecryptWithAes(byte[] cipherData, byte[] key)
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

        private void BtnVerificar_Click(object sender, EventArgs e)
        {
            if (networkStream == null || !tcpClient.Connected)
            {
                MessageBox.Show("Não conectado ao Servidor.");
                return;
            }
            if (!isAuthenticated)
            {
                MessageBox.Show("É necessário ter sessão iniciada para verificar mensagens.");
                return;
            }
            
            txtHashVerificada.Text = isLatestMessageValid ? "TRUE" : "FALSE";
            
            /* [DEBUG] */ if (__debug__) {txtMessages.AppendText($"{rsa.ToXmlString(false)}{Environment.NewLine}"); }// Exibe a nossa chave pública
        }
    }
}
