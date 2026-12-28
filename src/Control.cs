using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace NasDrive
{
    /// <summary>
    /// Lets scripts and assistants change settings in the running app:  NasDrive.exe --ctl "{'do':'list'}"
    /// One JSON object in, one out, over a named pipe that only this Windows user can open.
    /// </summary>
    static class Remote
    {
        static string PipeName { get { return "NasDrive.Control." + WindowsIdentity.GetCurrent().User.Value + Paths.Instance; } }

        public static void Listen(Func<Dictionary<string, object>, Task<object>> handler)
        {
            Thread t = new Thread(delegate()
            {
                PipeSecurity only = new PipeSecurity();
                only.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
                while (true)
                {
                    try
                    {
                        using (NamedPipeServerStream p = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                            PipeTransmissionMode.Byte, PipeOptions.None, 65536, 65536, only))
                        {
                            p.WaitForConnection();
                            StreamReader r = new StreamReader(p, new UTF8Encoding(false));
                            string line = r.ReadLine();
                            byte[] b = Encoding.UTF8.GetBytes(Answer(line, handler) + "\n");
                            p.Write(b, 0, b.Length);
                            p.WaitForPipeDrain();
                        }
                    }
                    catch (IOException) { Thread.Sleep(200); }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        static string Answer(string line, Func<Dictionary<string, object>, Task<object>> handler)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            Dictionary<string, object> r = new Dictionary<string, object>();
            try
            {
                Dictionary<string, object> q = js.DeserializeObject(line ?? "") as Dictionary<string, object>;
                if (q == null) throw new Exception("Send one JSON object.");
                r["result"] = handler(q).Result;
                r["ok"] = true;
            }
            catch (Exception ex)
            {
                r["ok"] = false;
                r["error"] = Ui.Message(ex);
            }
            return js.Serialize(r);
        }

        public static int Send(string json)
        {
            string answer;
            try
            {
                using (NamedPipeClientStream p = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    p.Connect(5000);
                    byte[] b = Encoding.UTF8.GetBytes(json.Replace('\n', ' ').Replace('\r', ' ') + "\n");
                    p.Write(b, 0, b.Length);
                    answer = new StreamReader(p, Encoding.UTF8).ReadLine();
                }
            }
            catch (TimeoutException) { answer = "{\"ok\":false,\"error\":\"NasDrive is not running.\"}"; }
            byte[] o = Encoding.UTF8.GetBytes(answer + "\n");
            using (Stream s = Console.OpenStandardOutput()) s.Write(o, 0, o.Length);
            return answer != null && answer.Contains("\"ok\":true") ? 0 : 1;
        }
    }
}
