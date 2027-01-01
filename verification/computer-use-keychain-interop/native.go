package main

/*
#cgo LDFLAGS: -framework Security -framework CoreFoundation
#include <Security/Security.h>
#include <CoreFoundation/CoreFoundation.h>
#include <stdlib.h>
#include <string.h>
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
static int getUI(unsigned char *v) { return SecKeychainGetUserInteractionAllowed(v); }
static int setUI(unsigned char v) { return SecKeychainSetUserInteractionAllowed(v); }
static CFMutableDictionaryRef query(const char *s, const char *a) {
 CFMutableDictionaryRef q = CFDictionaryCreateMutable(NULL,0,&kCFTypeDictionaryKeyCallBacks,&kCFTypeDictionaryValueCallBacks);
 CFStringRef service = CFStringCreateWithCString(NULL,s,kCFStringEncodingUTF8);
 CFStringRef account = CFStringCreateWithCString(NULL,a,kCFStringEncodingUTF8);
 if (!q || !service || !account) abort();
 CFDictionarySetValue(q,kSecClass,kSecClassGenericPassword);
 CFDictionarySetValue(q,kSecAttrService,service);
 CFDictionarySetValue(q,kSecAttrAccount,account);
 CFDictionarySetValue(q,kSecAttrSynchronizable,kCFBooleanFalse);
 CFDictionarySetValue(q,kSecUseAuthenticationUI,kSecUseAuthenticationUIFail);
 CFRelease(service); CFRelease(account); return q;
}
#pragma clang diagnostic pop
// op: 0 presence only, 1 add, 2 exact read, 3 delete. Never enumerate.
static int operation(const char *s,const char *a,int op,const unsigned char *bytes) {
 CFMutableDictionaryRef q=query(s,a); CFTypeRef result=NULL; OSStatus status;
 if(op==0 || op==2) {
  CFDictionarySetValue(q,kSecMatchLimit,kSecMatchLimitOne);
  if(op==2) CFDictionarySetValue(q,kSecReturnData,kCFBooleanTrue);
  status=SecItemCopyMatching(q,op==2?&result:NULL);
  if(op==2 && status==0 && (!result || CFGetTypeID(result)!=CFDataGetTypeID() || CFDataGetLength(result)!=32 || memcmp(CFDataGetBytePtr(result),bytes,32))) status=1;
 } else if(op==1) {
  CFDataRef data=CFDataCreate(NULL,bytes,32);
  if(!data) abort();
  CFDictionarySetValue(q,kSecValueData,data); status=SecItemAdd(q,NULL); CFRelease(data);
 } else if(op==3) status=SecItemDelete(q);
 else status=errSecParam;
 if(result) CFRelease(result); CFRelease(q); return status;
}
*/
import "C"
import "unsafe"

type native struct{ service, account string }

func (n native) op(op int, value [32]byte) int {
	s, a := C.CString(n.service), C.CString(n.account)
	defer C.free(unsafe.Pointer(s))
	defer C.free(unsafe.Pointer(a))
	return int(C.operation(s, a, C.int(op), (*C.uchar)(unsafe.Pointer(&value[0]))))
}
func (native) getUI() (byte, int) { var v C.uchar; s := C.getUI(&v); return byte(v), int(s) }
func (native) setUI(v byte) int   { return int(C.setUI(C.uchar(v))) }
