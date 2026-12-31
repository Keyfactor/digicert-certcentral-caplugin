### 2.0.0  
* Initial Public Release  

### 2.0.1  
* Add configuration fields to support sync filtering  
* Bug fixes around SAN processing  

### 2.1.0  
* Add support for enrolling for client certs  
* Option to filter sync by division ID  
* Option to provide division ID for enrollment  
* Add support for secure_email_* SMIME product types  

### 2.1.1  
* Add configuration flag to support adding client auth EKU to ssl cert requests  
	* NOTE: This is a temporary feature which is planned for loss of support by Digicert in May 2026   
* For smime certs, use profile type defined on the product as the default if not supplied, rather than just defaulting to 'strict'  
* Hotfix for data type conversion  

### 2.1.2  
* Hotfix for incremental sync to default to a 6 day window if no previous incremental sync has run  
* Workaround for DigiCert API issue where retrieving the PEM data of multiple certificates in the same order can occasionally return duplicate data rather than the correct cert  
* Remove caching of product ID lookups from DigiCert account  

### 2.2.0  
* Add support for duplicating certs

### 2.2.1  
* Properly mark 'needs_approval' status as Pending rather than Failed  

### 2.3.0
* Add configuration flag to support adding KDC/SmartCardLogon EKU to ssl cert requests  

### 2.4.0  
* Add configuration flag to support Intel vPro EKU on ssl cert requests  
* Add ability to filter sync by product ID  
* Bug fix for SMIME cert renewal  
* Bug fix for template validation  

### 2.4.1  
* Fix for missing parameter errors  

### 2.5.0  
* Fix for checking if product is a DV cert to ignore organization checks  
* Performance enhancements to reduce API calls  
* Added null checks/error handling to catch bad certs on sync  
* Improved rate limiting handling based on DigiCert guidance  
* Improved handling of API error responses  
* Fixes for sync filtering  
* Incremental sync fix  

### 3.0.0  
* Add support for automated domain validation via DNS gateway plugins.  

### 3.0.1  
* Automated DNS validation now waits for DNS propagation: after publishing validation records, DigiCert is re-checked up to three times (after 5, 10, and 20 seconds) before the enrollment is returned as External Validation  
* Automated DNS validation now checks the dcv_status and order_status returned by DigiCert rather than treating any successful check-dcv response as validated; enrollments whose validation or order is still pending are returned as External Validation  
* Fix for failure to retrieve the certificate chain after successful domain validation: the chain response is now checked, and if the certificate cannot be retrieved yet it is picked up on the next sync rather than failing the enrollment  
* Add 'persistent-txt' as a valid DnsValidationMethod. Using it together with DnsValidationEnabled=true is a configuration error  
* DnsValidationMethod no longer defaults to 'email'. If it is not set, no DCV method is sent and DigiCert uses the account's default validation method. Unrecognized values are treated the same way rather than falling back to email  
* If DnsValidationEnabled is true, DnsValidationMethod must now be specified as either 'txt' or 'cname' ('email' and 'persistent-txt' are not allowed); otherwise the configuration is rejected and enrollments fail before an order is submitted to DigiCert  
