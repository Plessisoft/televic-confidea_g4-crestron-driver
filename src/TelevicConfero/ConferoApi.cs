using System;
using System.IO;
using System.Net;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TelevicConfero
{
    /// <summary>Refus de l'API, avec son code HTTP.</summary>
    public sealed class ConferoException : Exception
    {
        public int StatusCode { get; private set; }

        public ConferoException(int statusCode, string message) : base(message) { StatusCode = statusCode; }
    }

    /// <summary>Requetes JSON vers l'API client Confero.</summary>
    public sealed class ConferoApi
    {
        public const int HttpPort = 9080, HttpsPort = 9443;

        private readonly string _root;
        private readonly string _token;
        private readonly string _thumbprint;

        /// <param name="token">Jeton cree dans Confero, onglet API Settings</param>
        /// <param name="https">true si un certificat est installe sur le WAP</param>
        /// <param name="thumbprint">
        /// Empreinte SHA-1 d'un certificat auto-signe a accepter. Null : verification normale.
        /// </param>
        public ConferoApi(string host, string token, bool https = false, string thumbprint = null, int port = 0)
        {
            if (port == 0) port = https ? HttpsPort : HttpPort;
            _root = (https ? "https://" : "http://") + host + ":" + port + "/api/";
            _token = token;
            _thumbprint = thumbprint == null ? null : thumbprint.Replace(":", "").Replace(" ", "");
        }

        /// <summary>Renvoie la reponse JSON, ou null si elle est vide.</summary>
        /// <exception cref="ConferoException">Le systeme a refuse la demande</exception>
        /// <exception cref="IOException">Le systeme n'a pas repondu</exception>
        public JToken Send(string method, string path, object body = null, int timeout = 5000,
                           Action<HttpWebRequest> started = null)
        {
            var request = (HttpWebRequest)WebRequest.Create(_root + path);
            request.Method = method;
            request.Timeout = timeout;
            request.ReadWriteTimeout = timeout;
            request.Proxy = null;
            request.Accept = "application/json";
            request.Headers[HttpRequestHeader.Authorization] = "Bearer " + _token;
            request.ServicePoint.ConnectionLimit = 4;       // la notification occupe une connexion
            if (_thumbprint != null)
                request.ServerCertificateValidationCallback = (sender, certificate, chain, errors) =>
                    string.Equals(certificate.GetCertHashString(), _thumbprint, StringComparison.OrdinalIgnoreCase);
            if (started != null) started(request);

            try
            {
                if (body != null)
                {
                    byte[] data = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body));
                    request.ContentType = "application/json";
                    request.ContentLength = data.Length;
                    using (Stream stream = request.GetRequestStream()) stream.Write(data, 0, data.Length);
                }
                else if (method != "GET")
                {
                    request.ContentLength = 0;
                }
                using (var response = (HttpWebResponse)request.GetResponse())
                    return Read(response);
            }
            catch (WebException error)
            {
                var response = error.Response as HttpWebResponse;
                if (response == null) throw new IOException(error.Message, error);
                using (response) throw new ConferoException((int)response.StatusCode, Explain(response.StatusCode));
            }
            catch (JsonException error)
            {
                throw new IOException("reponse illisible : " + error.Message, error);
            }
        }

        private static JToken Read(HttpWebResponse response)
        {
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                string text = reader.ReadToEnd();
                return text.Trim().Length == 0 ? null : JToken.Parse(text);
            }
        }

        private static string Explain(HttpStatusCode code)
        {
            switch ((int)code)
            {
                case 400: return "demande refusee (400)";
                case 401: return "jeton API refuse (401)";
                case 405: return "fonction sans licence (405)";
                case 412: return "aucune reunion en cours (412)";
                default: return "erreur HTTP " + (int)code;
            }
        }
    }
}
