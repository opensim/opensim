./tests/regression/udp-regression.sh ./bin

examples:


PASS

c6770a796919531f9a38c901bfd5cb925b40b6c409a70bd826e3642b0ee43ad7  /opt/opensim/bin/OpenSim.Region.ClientStack.LindenUDP.dll

PASS active empty queue returns false
PASS active decoded texture returns true
PASS inactive view ignores pending texture
PASS closed manager ignores pending texture
PASS late callback after manager removal returns false
PASS missing manager with active flag still true returns false
PASS unsubscribed UDP client schedules no work
Failures: 0


FAIL

095fc176ce24cd1796ce1f6465fec961d43acfc1d88e471e0cb1e48c6c535de8  /opt/opensim/bin/OpenSim.Region.ClientStack.LindenUDP.dll

PASS active empty queue returns false
PASS active decoded texture returns true
FAIL inactive view ignores pending texture (unexpected result)
FAIL closed manager ignores pending texture (unexpected result)
FAIL late callback after manager removal returns false System.NullReferenceException: Object reference not set to an instance of an object.
   at OpenSim.Region.ClientStack.LindenUDP.LLClientView.HandleHasUpdates(ThrottleOutPacketTypeFlags categories) in /opt/opensim/OpenSim/Region/ClientStack/Linden/UDP/LLClientView.cs:line 5855
   at InvokeStub_LLClientView.HandleHasUpdates(Object, Span`1)
   at System.Reflection.MethodBaseInvoker.InvokeWithOneArg(Object obj, BindingFlags invokeAttr, Binder binder, Object[] parameters, CultureInfo culture)
FAIL missing manager with active flag still true returns false System.NullReferenceException: Object reference not set to an instance of an object.
   at OpenSim.Region.ClientStack.LindenUDP.LLClientView.HandleHasUpdates(ThrottleOutPacketTypeFlags categories) in /opt/opensim/OpenSim/Region/ClientStack/Linden/UDP/LLClientView.cs:line 5855
   at InvokeStub_LLClientView.HandleHasUpdates(Object, Span`1)
   at System.Reflection.MethodBaseInvoker.InvokeWithOneArg(Object obj, BindingFlags invokeAttr, Binder binder, Object[] parameters, CultureInfo culture)
FAIL unsubscribed UDP client schedules no work System.NullReferenceException: Object reference not set to an instance of an object.
   at OpenSim.Region.ClientStack.LindenUDP.LLUDPClient.BeginFireQueueEmpty(ThrottleOutPacketTypeFlags categories) in /opt/opensim/OpenSim/Region/ClientStack/Linden/UDP/LLUDPClient.cs:line 711
   at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
   at System.Reflection.MethodBaseInvoker.InvokeDirectByRefWithFewArgs(Object obj, Span`1 copyOfArgs, BindingFlags invokeAttr)
Failures: 5
