using Keyfactor.AnyGateway.Extensions;
using Keyfactor.Common;
using Keyfactor.Common.Exceptions;
using Keyfactor.Extensions.CAPlugin.DigiCert.API;
using Keyfactor.Extensions.CAPlugin.DigiCert.Client;
using Keyfactor.Extensions.CAPlugin.DigiCert.Models;
using Keyfactor.Logging;
using Keyfactor.PKI;
using Keyfactor.PKI.Enums;
using Keyfactor.PKI.Enums.EJBCA;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualBasic;
using Microsoft.Win32.SafeHandles;

using Newtonsoft.Json;

using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Pqc.Crypto.Falcon;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;

using static Keyfactor.PKI.PKIConstants.Microsoft;

using CertCentralConstants = Keyfactor.Extensions.CAPlugin.DigiCert.Constants;

namespace Keyfactor.Extensions.CAPlugin.DigiCert
{
	public class CertCentralCAPlugin : IAnyCAPlugin
	{
		private CertCentralConfig _config;
		private readonly ILogger _logger = LogHandler.GetClassLogger<CertCentralCAPlugin>();
		private ICertificateDataReader _certificateDataReader;
		private readonly IDomainValidatorFactory _domainValidatorFactory;

		private Dictionary<int, string> DCVTokens { get; } = new Dictionary<int, string>();

		// DigiCert dcv_method value for persistent DNS TXT validation
		private const string PersistentTxtDcvMethod = "persistent-txt";

		/// <summary>
		/// Returns an error message if DnsValidationEnabled is true and DnsValidationMethod is not 'txt' or 'cname', otherwise null.
		/// </summary>
		private static string GetDnsValidationConfigError(string method, bool dnsValidationEnabled)
		{
			if (!dnsValidationEnabled
				|| string.Equals(method, "txt", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(method, "cname", StringComparison.OrdinalIgnoreCase))
			{
				return null;
			}

			if (string.IsNullOrWhiteSpace(method))
			{
				return "DnsValidationMethod must be specified when DnsValidationEnabled is true. Valid values are 'txt' and 'cname'.";
			}

			return $"DnsValidationMethod '{method}' is not available for automated validation. Valid values are 'txt' and 'cname'.";
		}

		// Wait before each check-dcv attempt after publishing DNS validation records (to allow for DNS propagation)
		private static readonly TimeSpan[] DcvCheckDelays = { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20) };

		public CertCentralCAPlugin(IDomainValidatorFactory domainValidatorFactory)
		{
			_domainValidatorFactory = domainValidatorFactory;
		}
		public void Initialize(IAnyCAPluginConfigProvider configProvider, ICertificateDataReader certificateDataReader)
		{
			_certificateDataReader = certificateDataReader;
			string rawConfig = JsonConvert.SerializeObject(configProvider.CAConnectionData);
			_config = JsonConvert.DeserializeObject<CertCentralConfig>(rawConfig);
		}

		/// <summary>
		/// Enroll for a certificate
		/// </summary>
		/// <param name="csr">The CSR for the certificate request</param>
		/// <param name="subject">The subject string</param>
		/// <param name="san">The list of SANs</param>
		/// <param name="productInfo">Collection of product information and options. Includes both product-level config options as well as custom enrollment fields.</param>
		/// <param name="requestFormat">The format of the request</param>
		/// <param name="enrollmentType">The type of enrollment (new, renew, reissue)</param>
		/// <returns>The result of the enrollment</returns>
		/// <exception cref="Exception"></exception>
		public async Task<EnrollmentResult> Enroll(string csr, string subject, Dictionary<string, string[]> san, EnrollmentProductInfo productInfo, RequestFormat requestFormat, EnrollmentType enrollmentType)
		{
			_logger.MethodEntry(LogLevel.Trace);

			string sans = string.Join(";", san.Select(s => string.Format("{0}:{1}", s.Key, string.Join(",", s.Value))));
			string paramsList = string.Join(";", productInfo.ProductParameters.Select(x => string.Format("{0}={1}", x.Key, x.Value)));
			_logger.LogTrace($"Attempting to enroll for certificate with:\nSubject: {subject}\nSANs: {sans}\nParams: {paramsList}\nCSR: {csr}");

			if (Constants.ProductTypes.SMIME_CERT.Contains(productInfo.ProductID, StringComparer.OrdinalIgnoreCase))
			{
				return EnrollForSmimeCert(csr, subject, san, productInfo, enrollmentType);
			}

			OrderResponse orderResponse = new OrderResponse();
			CertCentralCertType certType = CertCentralCertType.GetAllTypes(_config).FirstOrDefault(x => x.ProductCode.Equals(productInfo.ProductID));
			OrderRequest orderRequest = new OrderRequest(certType);

			string typeOfCert = (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.CERT_TYPE)) ? productInfo.ProductParameters[CertCentralConstants.Config.CERT_TYPE].ToLower() : "ssl";

			var days = 365;
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.LIFETIME) && !string.IsNullOrEmpty(productInfo.ProductParameters[CertCentralConstants.Config.LIFETIME]))
			{
				days = int.Parse(productInfo.ProductParameters[CertCentralConstants.Config.LIFETIME]);
			}
			int validityYears = 0;
			DateTime? customExpirationDate = null;
			switch (days)
			{
				case 365:
				case 730:
				case 1095:
					validityYears = days / 365;
					break;
				default:
					customExpirationDate = DateTime.Now.AddDays(days);
					break;
			}

			// Convert to case-insensitive dictionary
			Dictionary<string, string[]> sandict = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
			foreach (var s in san)
			{
				sandict.Add(s.Key, s.Value);
			}

			List<string> dnsNames = new List<string>();
			List<string> emails = new List<string>();
			if (sandict.ContainsKey("Dns"))
			{
				dnsNames = new List<string>(san["Dns"]);
			}
			if (sandict.ContainsKey("dnsname"))
			{
				dnsNames = new List<string>(san["dnsname"]);
			}
			if (sandict.ContainsKey("Email"))
			{
				emails = new List<string>(san["Email"]);
			}
			if (sandict.ContainsKey("Rfc822Name"))
			{
				emails = new List<string>(san["Rfc822Name"]);
			}

			X509Name subjectParsed = null;
			string commonName = null, organization = null, orgUnit = null;
			try
			{
				subjectParsed = new X509Name(true, PKIConstants.X509.OIDLookup, subject);
				commonName = subjectParsed.GetValueList(X509Name.CN).Cast<string>().LastOrDefault();
				organization = subjectParsed.GetValueList(X509Name.O).Cast<string>().LastOrDefault();
				orgUnit = subjectParsed.GetValueList(X509Name.OU).Cast<string>().LastOrDefault();
			}
			catch (Exception exc)
			{
				_logger.LogInformation($"Error while parsing subject. This might be expected. Error message: {exc.Message}");
			}

			if (commonName == null)
			{
				if (typeOfCert.Equals("ssl") && dnsNames.Count > 0)
				{
					commonName = dnsNames[0];
				}
				else if (typeOfCert.Equals("client") && emails.Count > 0)
				{
					commonName = emails[0];
				}
				else
				{
					throw new Exception("No Common Name or SAN provided, unable to enroll");
				}
			}
			else
			{
				if (typeOfCert.Equals("client") && emails.Count == 0)
				{
					emails.Add(commonName);
				}
			}

			if (productInfo.ProductParameters.TryGetValue(CertCentralConstants.RequestAttributes.ORGANIZATION_NAME, out string orgName))
			{
				// If org name is provided as a parameter, it overrides whatever is in the CSR
				if (!string.IsNullOrEmpty(orgName))
				{
					organization = orgName;
				}
			}

			string signatureHash = certType.signatureAlgorithm;

			CertCentralClient client = CertCentralClientUtilities.BuildCertCentralClient(_config);
			int? organizationId = null;
			// DV certs have no organization, so only do the org check if its a non-DV cert

			// Get product ID details.
			CertificateTypeDetailsRequest detailsRequest = new CertificateTypeDetailsRequest(productInfo.ProductID);

			// For pulling product ID details, we use the Connection-level Division ID rather than the template-level one.
			detailsRequest.ContainerId = null;
			if (_config.DivisionId.HasValue)
			{
				detailsRequest.ContainerId = _config.DivisionId.Value;
			}

			CertificateTypeDetailsResponse details = client.GetCertificateTypeDetails(detailsRequest);

			// Only do org check if the product type is NOT the group dv_ssl_certificate (https://dev.digicert.com/certcentral-apis/services-api/glossary.html#product-identifiers)
			if (!string.Equals(details.GroupName, CertCentralConstants.ProductTypes.DV_SSL_CERT, StringComparison.OrdinalIgnoreCase))
			{
				if (organization == null)
				{
					throw new Exception("No organization provided in either subject or attributes, unable to enroll");
				}

				ListOrganizationsResponse organizations = client.ListOrganizations(new ListOrganizationsRequest());
				if (organizations.Status == CertCentralBaseResponse.StatusType.ERROR)
				{
					_logger.LogError($"Error from CertCentral client: {organizations.Errors.First().message}");
				}

				Organization org = organizations.Organizations.FirstOrDefault(x => x.Name.Equals(organization, StringComparison.OrdinalIgnoreCase));
				if (org != null)
				{
					organizationId = org.Id;
				}
				else
				{
					throw new Exception($"Organization '{organization}' is invalid for this account, please check name");
				}
			}

			// Process metadata fields
			orderRequest.CustomFields = new List<MetadataField>();
			var metadataResponse = client.ListMetadata(new ListMetadataRequest());
			if (metadataResponse.MetadataFields != null && metadataResponse.MetadataFields.Count > 0)
			{
				var metadata = metadataResponse.MetadataFields.Where(m => m.Active).ToList();
				_logger.LogTrace($"Found {metadata.Count()} active metadata fields in the account");
				foreach (var field in metadata)
				{
					// See if the field has been provided in the request
					if (productInfo.ProductParameters.TryGetValue(field.Label, out string fieldValue))
					{
						_logger.LogTrace($"Found {field.Label} in the request, adding...");
						orderRequest.CustomFields.Add(new MetadataField() { MetadataId = field.Id, Value = fieldValue });
					}
				}
			}

			// Get Division ID (if present)
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.ENROLL_DIVISION_ID) && !string.IsNullOrEmpty(productInfo.ProductParameters[CertCentralConstants.Config.ENROLL_DIVISION_ID]))
			{
				orderRequest.Container = new CertificateOrderContainer();
				orderRequest.Container.Id = int.Parse(productInfo.ProductParameters[CertCentralConstants.Config.ENROLL_DIVISION_ID]);
			}

			// Get CA Cert ID (if present)
			string caCertId = null;
			if (productInfo.ProductParameters.ContainsKey("CACertId") && !string.IsNullOrEmpty(productInfo.ProductParameters["CACertId"]))
			{
				caCertId = (string)productInfo.ProductParameters["CACertId"];
			}
			// Set up request
			orderRequest.Certificate.CommonName = commonName;
			orderRequest.Certificate.CSR = csr;
			orderRequest.Certificate.SignatureHash = signatureHash;
			if (typeOfCert.Equals("ssl"))
			{
				orderRequest.Certificate.DNSNames = dnsNames;
			}
			else if (typeOfCert.Equals("client"))
			{
				orderRequest.Certificate.Emails = emails;
			}
			orderRequest.Certificate.CACertID = caCertId;
			orderRequest.SetOrganization(organizationId);
			if (!string.IsNullOrEmpty(orgUnit))
			{
				List<string> ous = new List<string>
				{
					orgUnit
				};
				orderRequest.Certificate.OrganizationUnits = ous;
			}

			// null means no DCV method is sent, so DigiCert uses the account's default method
			string dcvMethod = null;

			if (string.IsNullOrWhiteSpace(_config.DnsValidationMethod))
			{
				_logger.LogTrace("No DnsValidationMethod configured. Not specifying a DCV method; DigiCert will use the account default");
			}
			else if (string.Equals(_config.DnsValidationMethod, "email", StringComparison.OrdinalIgnoreCase))
			{
				_logger.LogTrace($"Selecting DCV method 'email'");
				dcvMethod = "email";
			}
			else if (string.Equals(_config.DnsValidationMethod, "txt", StringComparison.OrdinalIgnoreCase))
			{
				_logger.LogTrace($"Selecting DCV method 'dns-txt-token'");
				dcvMethod = "dns-txt-token";
			}
			else if (string.Equals(_config.DnsValidationMethod, "cname", StringComparison.OrdinalIgnoreCase))
			{
				_logger.LogTrace($"Selecting DCV method 'dns-cname-token'");
				dcvMethod = "dns-cname-token";
			}
			else if (string.Equals(_config.DnsValidationMethod, "persistent-txt", StringComparison.OrdinalIgnoreCase))
			{
				_logger.LogTrace($"Selecting DCV method '{PersistentTxtDcvMethod}'");
				dcvMethod = PersistentTxtDcvMethod;
			}
			else
			{
				_logger.LogWarning($"Unexpected DCV method '{_config.DnsValidationMethod}'. Not specifying a DCV method; DigiCert will use the account default");
				dcvMethod = null;
			}

			// Fail before placing an order that can't be validated as configured
			string dnsConfigError = GetDnsValidationConfigError(_config.DnsValidationMethod, _config.DnsValidationEnabled);
			if (dnsConfigError != null)
			{
				_logger.LogError(dnsConfigError);
				throw new Exception(dnsConfigError);
			}

			orderRequest.DCVMethod = dcvMethod;

			if (customExpirationDate != null)
			{
				orderRequest.CustomExpirationDate = customExpirationDate;
			}
			else
			{
				orderRequest.ValidityYears = validityYears;
			}

			var renewWindow = 90;
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.RENEWAL_WINDOW) && !string.IsNullOrEmpty(productInfo.ProductParameters[CertCentralConstants.Config.RENEWAL_WINDOW]))
			{
				renewWindow = int.Parse(productInfo.ProductParameters[CertCentralConstants.Config.RENEWAL_WINDOW]);
			}
			string priorCertSnString = null;
			string priorCertReqID = null;

			if (typeOfCert.Equals("ssl"))
			{
				bool clientAuth = false, kdc = false, intel = false;
				if (productInfo.ProductParameters.TryGetValue(CertCentralConstants.Config.INCLUDE_CLIENT_AUTH, out string clientAuthValue))
				{
					if (!bool.TryParse(clientAuthValue, out clientAuth))
					{
						_logger.LogError($"Could not parse 'IncludeClientAuthEKU' field as true or false. Check configuration. Value: {clientAuthValue}");
						throw new Exception($"Could not parse 'IncludeClientAuthEKU' field as true or false. Check configuration");
					}
				}
				if (productInfo.ProductParameters.TryGetValue(CertCentralConstants.Config.INCLUDE_KDC, out string kdcValue))
				{
					if (!bool.TryParse(kdcValue, out kdc))
					{
						_logger.LogError($"Could not parse 'IncludeKDCSmartCardLogonEKU' field as true or false. Check configuration. Value: {kdcValue}");
						throw new Exception($"Could not parse 'IncludeKDCSmartCardLogonEKU' field as true or false. Check configuration");
					}
				}
				if (productInfo.ProductParameters.TryGetValue(CertCentralConstants.Config.INCLUDE_INTEL, out string intelValue))
				{
					if (!bool.TryParse(intelValue, out intel))
					{
						_logger.LogError($"Could not parse 'IncludeIntelvProEKU' field as true or false. Check configuration. Value: {intelValue}");
						throw new Exception($"Could not parse 'IncludeIntelvProEKU' field as true or false. Check configuration");
					}
				}
				if ((clientAuth ? 1 : 0) + (kdc ? 1 : 0) + (intel ? 1 : 0) >= 2) //If more than one EKU option is selected
				{
					throw new Exception($"Cannot enroll for cert with more than one EKU option selected");
				}
				if (clientAuth)
				{
					orderRequest.Certificate.ProfileOption = "server_client_auth_eku";
					_logger.LogWarning($"{CertCentralConstants.Config.INCLUDE_CLIENT_AUTH}: Ability to include client auth EKU in SSL certs is currently planned to cease in March 2027. Make sure any workflows that depend on this feature are updated before then to avoid interruptions.");
				}
				else if (kdc)
				{
					orderRequest.Certificate.ProfileOption = "kdc_smart_card";
				}
				else if (intel)
				{
					orderRequest.Certificate.ProfileOption = "intel_vpro_eku";
				}
			}

			bool dupe = false;
			// Current gateway core leaves it up to the integration to determine if it is a renewal, a reissue, or a duplicate
			if (enrollmentType == EnrollmentType.RenewOrReissue)
			{
				//// Determine if we're going to do a renew, reissue, or duplicate.
				priorCertSnString = productInfo.ProductParameters["PriorCertSN"];
				_logger.LogTrace($"Attempting to retrieve the certificate with serial number {priorCertSnString}.");
				priorCertReqID = await _certificateDataReader.GetRequestIDBySerialNumber(priorCertSnString);
				if (string.IsNullOrEmpty(priorCertReqID))
				{
					throw new Exception($"No certificate with serial number '{priorCertSnString}' could be found.");
				}

				if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.DUPLICATE))
				{
					string dupStr = productInfo.ProductParameters[CertCentralConstants.Config.DUPLICATE].ToString();
					if (!bool.TryParse(dupStr, out dupe))
					{
						_logger.LogError($"Could not parse 'Duplicate' field as true or false. Check configuration. Value: {dupStr}");
						throw new Exception($"Could not parse 'Duplicate' field as true or false. Check configuration");
					}
				}
				if (!dupe)
				{
					var expDate = _certificateDataReader.GetExpirationDateByRequestId(priorCertReqID);

					var renewCutoff = DateTime.Now.AddDays(renewWindow * -1);

					if (expDate > renewCutoff)
					{
						_logger.LogTrace($"Certificate with serial number {priorCertSnString} is within renewal window");
						enrollmentType = EnrollmentType.Renew;
					}
					else
					{
						_logger.LogTrace($"Certificate with serial number {priorCertSnString} is not within renewal window. Reissuing...");
						enrollmentType = EnrollmentType.Reissue;
					}
				}
				else
				{
					_logger.LogTrace($"'Duplicate' flag set, performing duplication");
				}
			}

			if (dupe)
			{
				return await Duplicate(client, productInfo, priorCertReqID, commonName, csr, dnsNames, signatureHash, caCertId, dcvMethod);
			}

			// Check if the order has more validity in it (multi-year cert). If so, do a reissue instead of a renew
			if (enrollmentType == EnrollmentType.Renew)
			{
				// Get the old cert so we can properly construct the request.
				_logger.LogTrace($"Checking for additional order validity.");
				priorCertReqID = await _certificateDataReader.GetRequestIDBySerialNumber(priorCertSnString);
				if (string.IsNullOrEmpty(priorCertReqID))
				{
					throw new Exception($"No certificate with serial number '{priorCertSnString}' could be found.");
				}

				// Get order ID
				_logger.LogTrace("Attempting to parse the order ID from the AnyGateway certificate.");
				uint orderId = 0;
				try
				{
					orderId = uint.Parse(priorCertReqID.Split('-').First());
				}
				catch (Exception e)
				{
					throw new Exception($"There was an error parsing the order ID from the certificate: {e.Message}", e);
				}

				ViewCertificateOrderResponse certOrder = client.ViewCertificateOrder(new ViewCertificateOrderRequest(orderId));

				if (certOrder.order_valid_till.HasValue && certOrder.order_valid_till.Value.AddDays(renewWindow * -1) > DateTime.UtcNow)
				{
					_logger.LogTrace($"Additional order validity found. Reissuing cert with new expiration.");
					enrollmentType = EnrollmentType.Reissue;
				}
				else
				{
					_logger.LogTrace($"No additional order validity found. Renewing certificate.");
				}
			}


			_logger.LogTrace("Making request to Enroll");

			orderRequest.SkipApproval = true;

			switch (enrollmentType)
			{
				case EnrollmentType.New:
					return await NewCertificate(client, orderRequest, commonName, dcvMethod);

				case EnrollmentType.Reissue:
					return await Reissue(client, productInfo, priorCertReqID, commonName, csr, dnsNames, signatureHash, caCertId, dcvMethod);

				case EnrollmentType.Renew:
					return await Renew(client, orderRequest, productInfo, priorCertReqID, commonName, dcvMethod);

				default:
					throw new Exception($"The enrollment type '{enrollmentType}' is invalid for the DigiCert gateway.");
			}
		}

		/// <summary>
		/// Get the annotations for the CA Connector-level configuration fields
		/// </summary>
		/// <returns></returns>
		public Dictionary<string, PropertyConfigInfo> GetCAConnectorAnnotations()
		{
			return new Dictionary<string, PropertyConfigInfo>()
			{
				[CertCentralConstants.Config.APIKEY] = new PropertyConfigInfo()
				{
					Comments = "API Key for connecting to DigiCert",
					Hidden = true,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.DIVISION_ID] = new PropertyConfigInfo()
				{
					Comments = "Division ID to use for retrieving product details (only if account is configured with per-divison product settings)",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.REGION] = new PropertyConfigInfo()
				{
					Comments = "The geographic region that your DigiCert CertCentral account is in. Valid options are US and EU.",
					Hidden = false,
					DefaultValue = "US",
					Type = "String"
				},
				[CertCentralConstants.Config.REVOKE_CERT] = new PropertyConfigInfo()
				{
					Comments = "Default DigiCert behavior on revocation requests is to revoke the entire order. If this value is changed to 'true', revocation requests will instead just revoke the individual certificate.",
					Hidden = false,
					DefaultValue = false,
					Type = "Boolean"
				},

				[CertCentralConstants.Config.SYNC_CA_FILTER] = new PropertyConfigInfo()
				{
					Comments = "If you list one or more CA IDs here (comma-separated), the sync process will only sync records from those CAs. If you want to sync all CA IDs, leave this field empty.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.SYNC_DIV_FILTER] = new PropertyConfigInfo()
				{
					Comments = "If you list one or more Divison IDs (also known as Container IDs) here (comma-separated), the sync process will filter records to only return orders from those divisions. If you want to sync all divisions, leave this field empty. Note that this has no relationship to the value of the DivisionId config field.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.SYNC_PROD_FILTER] = new PropertyConfigInfo()
				{
					Comments = "If you list one or more Product IDs here (comma-separated), the sync process will filter records to only return orders of those product types. Leave empty to sync all products.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.FILTER_EXPIRED] = new PropertyConfigInfo()
				{
					Comments = "If set to 'true', syncing will apply a filter to not return orders that are expired for longer than specified in SyncExpirationDays.",
					Hidden = false,
					DefaultValue = false,
					Type = "Boolean"
				},
				[CertCentralConstants.Config.SYNC_EXPIRATION_DAYS] = new PropertyConfigInfo()
				{
					Comments = "If FilterExpiredOrders is set to true, this setting determines how many days in the past to still return expired orders. For example, a value of 30 means the sync will return any certs that expired within the past 30 days. A value of 0 means the sync will not return any certs that expired before the current day. This value is ignored if FilterExpiredOrders is false.",
					Hidden = false,
					DefaultValue = 30,
					Type = "Number"
				},
				[CertCentralConstants.Config.DNS_VALIDATION_METHOD] = new PropertyConfigInfo()
				{
					Comments = "The DNS validation method to use. Valid values are 'email', 'txt', 'cname', and 'persistent-txt'. If left empty, no method " +
							   "is specified and DigiCert uses the account's default validation method. When DnsValidationEnabled is true, a method must be specified and " +
							   "must be either 'txt' or 'cname' ('txt' is preferred). 'email' and 'persistent-txt' cannot be used when " +
							   "DnsValidationEnabled is true.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.DNS_VALIDATION_ENABLED] = new PropertyConfigInfo()
				{
					Comments = "Enable automated DNS (TXT or CNAME) domain control validation. When enabled, the plugin " +
							   "requests TXT-based or CNAME-based validation from DigiCert and publishes the returned record via the " +
							   "DNS provider plugin resolved by the AnyCA Gateway. Requires a DNS provider plugin (e.g. Azure, " +
							   "Cloudflare, etc) to be deployed and configured on the gateway. When disabled, requests that require validation " +
							   "will be flagged as External Validation, and the validation token, if needed depending on the DNS Validation method, " +
							   "will be returned.",
					Hidden = false,
					DefaultValue = false,
					Type = "Boolean"
				},
				[CertCentralConstants.Config.ENABLED] = new PropertyConfigInfo()
				{
					Comments = "Flag to Enable or Disable gateway functionality. Disabling is primarily used to allow creation of the CA prior to configuration information being available.",
					Hidden = false,
					DefaultValue = true,
					Type = "Boolean"
				}
			};
		}

		/// <summary>
		/// Get the list of valid product IDs from DigiCert
		/// </summary>
		/// <returns></returns>
		public List<string> GetProductIds()
		{
			try
			{
				string authAPIKey = _config.APIKey;
				string region = _config.Region;
				CertCentralClient client = new CertCentralClient(authAPIKey, region);

				// Get product types.
				CertificateTypesResponse productTypesResponse = client.GetAllCertificateTypes();

				// If we couldn't get the types, return an empty comment.
				if (productTypesResponse.Status != CertCentralBaseResponse.StatusType.SUCCESS)
				{
					_logger.LogError($"Unable to retrieve product list: {productTypesResponse.Errors[0]}");
					return new List<string>();
				}

				return productTypesResponse.Products.Select(x => x.NameId).ToList();
			}
			catch (Exception ex)
			{
				// Swallow exceptions and return an empty string.
				_logger.LogError($"Unable to retrieve product list: {ex.Message}");
				return new List<string>();
			}
		}


		/// <summary>
		/// Retrieve a single record from DigiCert
		/// </summary>
		/// <param name="caRequestID">The gateway request ID of the record to retrieve, in the format 'orderID-certID'</param>
		/// <returns></returns>
		public async Task<AnyCAPluginCertificate> GetSingleRecord(string caRequestID)
		{
			_logger.MethodEntry(LogLevel.Trace);
			// Split ca request id into order and cert id
			string[] idParts = caRequestID.Split('-');
			int orderId = Int32.Parse(idParts.First());
			string certId = idParts.Last();
			int certIdInt = Int32.Parse(certId);

			// Get status of cert and the cert itself from Digicert
			CertCentralClient client = CertCentralClientUtilities.BuildCertCentralClient(_config);
			ViewCertificateOrderResponse orderResponse = client.ViewCertificateOrder(new ViewCertificateOrderRequest((uint)orderId));

			var orderCerts = GetAllCertsForOrder(orderId, orderResponse);

			StatusOrder certToCheck = orderCerts.Where(c => c.certificate_id == certIdInt).First();

			string certificate = null;
			int status = GetCertificateStatusFromCA(certToCheck.status, orderId);
			if (status == (int)EndEntityStatus.GENERATED || status == (int)EndEntityStatus.REVOKED)
			{
				// We have a status where there may be a cert to download, try to download it
				CertificateChainResponse certificateChainResponse = client.GetCertificateChain(new CertificateChainRequest(certId));
				if (certificateChainResponse.Status == CertCentralBaseResponse.StatusType.SUCCESS)
				{
					if (certificateChainResponse.Intermediates.Count > 0)
					{
						certificate = certificateChainResponse.Intermediates[0].PEM;
					}
					else
					{
						throw new Exception($"No PEM certificate returned for certificate {certId} in order {orderId}. This could be due to a certificate that provisioned via an alternative method, such as a physical token.");
					}
				}
				else
				{
					_logger.LogWarning($"Unexpected error downloading certificate {certId} for order {orderId}: {certificateChainResponse.Errors.FirstOrDefault()?.message}");
				}
			}
			_logger.MethodExit(LogLevel.Trace);
			return new AnyCAPluginCertificate
			{
				CARequestID = caRequestID,
				Certificate = certificate,
				Status = status,
				ProductID = orderResponse.product.name_id,
				RevocationDate = GetRevocationDate(orderResponse)
			};
		}

		/// <summary>
		/// Get the annotations for the product-level configuration fields
		/// </summary>
		/// <returns></returns>
		public Dictionary<string, PropertyConfigInfo> GetTemplateParameterAnnotations()
		{
			return new Dictionary<string, PropertyConfigInfo>()
			{
				[CertCentralConstants.Config.LIFETIME] = new PropertyConfigInfo()
				{
					Comments = "OPTIONAL: The number of days of validity to use when requesting certs. If not provided, default is 365.",
					Hidden = false,
					DefaultValue = 365,
					Type = "Number"
				},
				[CertCentralConstants.Config.CA_CERT_ID] = new PropertyConfigInfo()
				{
					Comments = "OPTIONAL: ID of issuing CA to use by DigiCert. If not provided, the default for your account will be used.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.RequestAttributes.ORGANIZATION_NAME] = new PropertyConfigInfo()
				{
					Comments = "OPTIONAL: For requests that will not have a subject (such as ACME) you can use this field to provide the organization name. Value supplied here will override any CSR values, so do not include this field if you want the organization from the CSR to be used.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.RENEWAL_WINDOW] = new PropertyConfigInfo()
				{
					Comments = "OPTIONAL: The number of days from certificate expiration that the gateway should do a renewal rather than a reissue. If not provided, default is 90.",
					Hidden = false,
					DefaultValue = 90,
					Type = "Number"
				},
				[CertCentralConstants.Config.CERT_TYPE] = new PropertyConfigInfo()
				{
					Comments = "OPTIONAL: The type of cert to enroll for. Valid values are 'ssl' and 'client'. The value provided here must be consistant with the ProductID. If not provided, default is 'ssl'. Ignored for secure_email_* product types.",
					Hidden = false,
					DefaultValue = "ssl",
					Type = "String"
				},
				[CertCentralConstants.Config.INCLUDE_CLIENT_AUTH] = new PropertyConfigInfo()
				{
					Comments = "OPTIONAL for SSL certs, ignored otherwise. If set to 'true', SSL certs enrolled under this template will have the Client Authentication EKU added to the request. NOTE: Only one EKU option can be set for any given enrollment. NOTE: This feature is currently planned to be removed by DigiCert in March 2027.",
					Hidden = false,
					DefaultValue = false,
					Type = "Boolean"
				},
				[CertCentralConstants.Config.INCLUDE_KDC] = new PropertyConfigInfo()
				{
					Comments = "OPTIONAL for SSL certs, ignored otherwise. If set to 'true', SSL certs enrolled under this template will have the KDC/SmartCardLogon EKU added to the request. NOTE: Only one EKU option can be set for any given enrollment.",
					Hidden = false,
					DefaultValue = false,
					Type = "Boolean"
				},
				[CertCentralConstants.Config.INCLUDE_INTEL] = new PropertyConfigInfo()
				{
					Comments = "OPTIONAL for SSL certs, ignored otherwise. If set to 'true', SSL certs enrolled under this template will have the Intel vPro EKU added to the request. NOTE: Only one EKU option can be set for any given enrollment.",
					Hidden = false,
					DefaultValue = false,
					Type = "Boolean"
				},
				[CertCentralConstants.Config.ENROLL_DIVISION_ID] = new PropertyConfigInfo()
				{
					Comments = "OPTIONAL: The division (container) ID to use for enrollments against this template.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.COMMON_NAME_INDICATOR] = new PropertyConfigInfo()
				{
					Comments = "Required for secure_email_sponsor and secure_email_organization products, ignored otherwise. Defines the source of the common name. Valid values are: email_address, given_name_surname, pseudonym, organization_name",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.PROFILE_TYPE] = new PropertyConfigInfo()
				{
					Comments = "Optional for secure_email_* types, ignored otherwise. Valid values are: strict, multipurpose. Use 'multipurpose' if your cert includes any additional EKUs such as client auth. Default if not provided is dependent on product configuration within Digicert portal.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.FIRST_NAME] = new PropertyConfigInfo()
				{
					Comments = "Required for secure_email_* types if CommonNameIndicator is given_name_surname, ignored otherwise.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.LAST_NAME] = new PropertyConfigInfo()
				{
					Comments = "Required for secure_email_* types if CommonNameIndicator is given_name_surname, ignored otherwise.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.PSEUDONYM]	= new PropertyConfigInfo()
				{
					Comments = "Required for secure_email_* types if CommonNameIndicator is pseudonym, ignored otherwise.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[CertCentralConstants.Config.SMIME_USAGE] = new PropertyConfigInfo()
				{
					Comments = "Required for secure_email_* types, ignored otherwise. The primary usage of the certificate. Valid values are: signing, key_management, dual_use",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				}
			};
		}

		/// <summary>
		/// Verify connectivity with the DigiCert web service
		/// </summary>
		/// <returns></returns>
		/// <exception cref="Exception"></exception>
		public async Task Ping()
		{
			_logger.MethodEntry(LogLevel.Trace);
			if (!_config.Enabled)
			{
				_logger.LogWarning($"The CA is currently in the Disabled state. It must be Enabled to perform operations. Skipping connectivity test...");
				_logger.MethodExit(LogLevel.Trace);
				return;
			}

			
			try
			{
				CertCentralClient client = CertCentralClientUtilities.BuildCertCentralClient(_config);

				_logger.LogDebug("Attempting to ping DigiCert API.");
				ListDomainsResponse response = client.ListDomains(new ListDomainsRequest());

				if (response.Errors.Count > 0)
				{
					throw new Exception($"Error attempting to ping DigiCert: {string.Join("\n", response.Errors)}");
				}

				_logger.LogDebug("Successfully pinged DigiCert API.");
			}
			catch (Exception e)
			{
				_logger.LogError($"There was an error contacting DigiCert: {e.Message}.");
				throw new Exception($"Error attempting to ping DigiCert: {e.Message}.", e);
			}
			_logger.MethodExit(LogLevel.Trace);
		}

		/// <summary>
		/// Revoke either a single certificate or an order, depending on your configuration settings
		/// </summary>
		/// <param name="caRequestID"></param>
		/// <param name="hexSerialNumber"></param>
		/// <param name="revocationReason"></param>
		/// <returns></returns>
		/// <exception cref="COMException"></exception>
		/// <exception cref="Exception"></exception>
		public async Task<int> Revoke(string caRequestID, string hexSerialNumber, uint revocationReason)
		{
			_logger.MethodEntry(LogLevel.Trace);
			int orderId = Int32.Parse(caRequestID.Substring(0, caRequestID.IndexOf('-')));
			int certId = Int32.Parse(caRequestID.Substring(caRequestID.IndexOf('-') + 1));
			CertCentralClient client = CertCentralClientUtilities.BuildCertCentralClient(_config);
			ViewCertificateOrderResponse orderResponse = client.ViewCertificateOrder(new ViewCertificateOrderRequest((uint)orderId));
			if (orderResponse.Status == CertCentralBaseResponse.StatusType.ERROR || orderResponse.status.ToLower() != "issued")
			{
				string errorMessage = String.Format("Request {0} was not found in CertCentral database or is not valid", orderId);
				_logger.LogInformation(errorMessage);
				throw new COMException(errorMessage, HRESULTs.PROP_NOT_FOUND);
			}
			string req = "";
			RequestSummary request_temp = orderResponse.requests.FirstOrDefault(x => x.status == "approved");
			if (request_temp != null && !String.IsNullOrEmpty(request_temp.comments) && request_temp.comments.Contains("CERTIFICATE_REQUESTOR:"))
			{
				req = request_temp.comments.Replace("CERTIFICATE_REQUESTOR:", "").Trim();
			}
			_logger.LogTrace("Making request to Revoke");
			RevokeCertificateResponse revokeResponse;
			if (_config.RevokeCertificateOnly.HasValue && _config.RevokeCertificateOnly.Value)
			{
				_logger.LogInformation($"Attempting to revoke certificate with CA Request Id {caRequestID} and serial number {hexSerialNumber}. RevokeCertificateOnly is true, so revoking single certificate.");
				revokeResponse = client.RevokeCertificate(new RevokeCertificateRequest(certId) { comments = Conversions.RevokeReasonToString(revocationReason) });
			}
			else
			{
				_logger.LogInformation($"Attempting to revoke certificate with CA Request Id {caRequestID} and serial number {hexSerialNumber}. RevokeCertificateOnly is false, so revoking the entire order.");
				revokeResponse = client.RevokeCertificate(new RevokeCertificateByOrderRequest(orderResponse.id) { comments = Conversions.RevokeReasonToString(revocationReason) });
			}

			if (revokeResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
			{
				string errMsg = $"Unable to revoke certificate {caRequestID}. Error(s): {string.Join(";", revokeResponse.Errors.Select(e => e.message))}";
				_logger.LogError(errMsg);
				throw new Exception(errMsg);
			}

			var updateRequest = client.UpdateRequestStatus(new UpdateRequestStatusRequest(revokeResponse.request_id) { Status = "approved" });

			_logger.MethodExit(LogLevel.Trace);
			if (updateRequest.Status == CertCentralBaseResponse.StatusType.ERROR)
			{
				string errMsg = $"Unable to approve revocation request. Manual approval through the DigiCert portal required. Verify that the gateway API key has administrator rights for future revocations.";
				_logger.LogError(errMsg);
				throw new Exception(errMsg);
			}
			return (int)EndEntityStatus.REVOKED;
		}

		/// <summary>
		/// Perform an inventory of DigiCert certs
		/// </summary>
		/// <param name="blockingBuffer">Buffer to return retrieved certs in</param>
		/// <param name="lastSync">DateTime of the last sync performed</param>
		/// <param name="fullSync">If true, return all certs from DigiCert. If false, only return certs that are new or changed status since the lastSync time.</param>
		/// <param name="cancelToken"></param>
		/// <returns></returns>
		/// <exception cref="Exception"></exception>
		public async Task Synchronize(BlockingCollection<AnyCAPluginCertificate> blockingBuffer, DateTime? lastSync, bool fullSync, CancellationToken cancelToken)
		{
			_logger.MethodEntry(LogLevel.Trace);

			// DigiCert issue with treating the timezone as mountain time. -7 hours to accomodate DST
			// If no last sync, use a 6 day window for the sync range (only relevant for incremental syncs)
			lastSync = lastSync.HasValue ? lastSync.Value.AddHours(-7) : DateTime.UtcNow.AddDays(-5); 
			DateTime? utcDate = DateTime.UtcNow.AddDays(1);
			if ((utcDate.Value - lastSync.Value).Days > 6)
			{
				lastSync = DateTime.UtcNow.AddDays(-5);
			}
			string lastSyncFormat = FormatSyncDate(lastSync);
			string todaySyncFormat = FormatSyncDate(utcDate);

			List<AnyCAPluginCertificate> certs = new List<AnyCAPluginCertificate>();
			List<StatusOrder> certsToSync = new List<StatusOrder>();

			_logger.LogDebug("Attempting to create a CertCentral client");
			CertCentralClient client = CertCentralClientUtilities.BuildCertCentralClient(_config);

			List<string> skippedOrders = new List<string>();
			int certCount = 0;

			string syncCAstring = _config.SyncCAFilter ?? string.Empty;
			_logger.LogTrace($"Sync CAs: {syncCAstring}");
			List<string> caList = _config.SyncCAs;

			caList = caList.Select(c => c?.Trim().ToUpper()).Where(c => !string.IsNullOrEmpty(c)).ToList();

			List<string> divFilters = new List<string>();
			if (!string.IsNullOrEmpty(_config.SyncDivisionFilter))
			{
				divFilters.AddRange(_config.SyncDivisionFilter.Split(','));
			}
			List<string> productFilters = new List<string>();
			if (!string.IsNullOrEmpty(_config.SyncProductFilter))
			{
				_logger.LogTrace($"Sync Products: {_config.SyncProductFilter}");
				productFilters = _config.SyncProducts;
			}

			if (fullSync)
			{
				bool ignoreExpired = false; int expiredWindow = 0; 
				if (_config.FilterExpiredOrders.HasValue && _config.FilterExpiredOrders.Value)
				{
					ignoreExpired = true;
					if (_config.SyncExpirationDays.HasValue)
					{
						expiredWindow = _config.SyncExpirationDays.Value;
					}
				}

				long time = DateTime.Now.Ticks;
				long starttime = time;
				_logger.LogDebug($"SYNC: Starting sync at time {time}");
				List<Order> allOrders = new List<Order>();

				ListCertificateOrdersResponse ordersResponse = client.ListAllCertificateOrders(ignoreExpired, expiredWindow, divFilters, productFilters);
				if (ordersResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
				{
					Error error = ordersResponse.Errors[0];
					_logger.LogError("Error in listing all certificate orders");
					throw new Exception($"DigiCert CertCentral web service returned {error.code} - {error.message} when retrieving all rows");
				}
				else
				{
					allOrders.AddRange(ordersResponse.orders);
				}


				_logger.LogDebug($"SYNC: Found {allOrders.Count} records");
				foreach (var orderDetails in allOrders)
				{
					List<AnyCAPluginCertificate> orderCerts = new List<AnyCAPluginCertificate>();
					try
					{
						cancelToken.ThrowIfCancellationRequested();
						string caReqId = orderDetails.id + "-" + orderDetails.certificate.id;
						_logger.LogDebug($"SYNC: Retrieving certs for order id {orderDetails.id}");
						orderCerts = GetAllConnectorCertsForOrder(caReqId, caList, divFilters, productFilters);
						if (orderCerts == null || orderCerts.Count == 0)
						{
							continue;
						}
						_logger.LogDebug($"SYNC: Retrieved {orderCerts.Count} certs at time {DateTime.Now.Ticks}");
					}
					catch
					{
						skippedOrders.Add(orderDetails.id.ToString());
						_logger.LogWarning($"An error occurred attempting to sync order '{orderDetails.id}'. This order will be skipped.");
						continue;
					}

					foreach (var cert in orderCerts)
					{
						certCount++;
						blockingBuffer.Add(cert);
					}

				}
				_logger.LogDebug($"SYNC: Complete after {DateTime.Now.Ticks - starttime} ticks");
			}
			else
			{
				StatusChangesResponse statusChangesResponse = client.StatusChanges(new StatusChangesRequest(lastSyncFormat, todaySyncFormat));
				if (statusChangesResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
				{
					Error error = statusChangesResponse.Errors[0];
					_logger.LogError("Error in retrieving list of status changes for partial sync");
					throw new Exception($"DigiCert CertCentral web service returned {error.code} - {error.message} when retrieving list of status changes");
				}
				if (statusChangesResponse.orders?.Count > 0)
				{
					int orderCount = statusChangesResponse.orders.Count;
					foreach (var order in statusChangesResponse.orders)
					{
						List<AnyCAPluginCertificate> orderCerts = new List<AnyCAPluginCertificate>();
						try
						{
							cancelToken.ThrowIfCancellationRequested();
							string caReqId = order.order_id + "-" + order.certificate_id;
							orderCerts = GetAllConnectorCertsForOrder(caReqId, caList, divFilters, productFilters);
							if (orderCerts == null || orderCerts.Count == 0)
							{
								continue;
							}
						}
						catch
						{
							skippedOrders.Add(order.order_id.ToString());
							_logger.LogWarning($"An error occurred attempting to sync order '{order.order_id}'. This order will be skipped.");
							continue;
						}
						foreach (var cert in orderCerts)
						{
							certCount++;
							blockingBuffer.Add(cert);
						}
					}
				}
			}

			if (cancelToken.IsCancellationRequested)
			{
				_logger.LogInformation("DigiCert CertCentral sync cancelled.");

				cancelToken.ThrowIfCancellationRequested();
			}

			if (skippedOrders?.Count > 0)
			{
				_logger.LogInformation($"Sync skipped the following orders: {string.Join(",", skippedOrders.ToArray())}");
			}
			_logger.LogInformation($"Sync complete with {certCount} certificates");
			_logger.MethodExit(LogLevel.Trace);
		}

		/// <summary>
		/// Validate CA Connection-level configuration fields
		/// </summary>
		/// <param name="connectionInfo"></param>
		/// <returns></returns>
		public async Task ValidateCAConnectionInfo(Dictionary<string, object> connectionInfo)
		{
			_logger.MethodEntry(LogLevel.Trace);
			try
			{
				if (!(bool)connectionInfo[CertCentralConstants.Config.ENABLED])
				{
					_logger.LogWarning($"The CA is currently in the Disabled state. It must be Enabled to perform operations. Skipping validation...");
					_logger.MethodExit(LogLevel.Trace);
					return;
				}
			}
			catch (Exception ex)
			{
				_logger.LogError($"Exception: {LogHandler.FlattenException(ex)}");
			}
			
			List<string> errors = new List<string>();

			_logger.LogTrace("Checking the API Key.");
			string apiKey = connectionInfo.ContainsKey(CertCentralConstants.Config.APIKEY) ? (string)connectionInfo[CertCentralConstants.Config.APIKEY] : string.Empty;
			if (string.IsNullOrWhiteSpace(apiKey))
			{
				errors.Add("The API Key is required.");
			}

			_logger.LogTrace("Checking the region.");
			string region = "US";
			if (connectionInfo.ContainsKey(CertCentralConstants.Config.REGION))
			{
				region = (string)connectionInfo[CertCentralConstants.Config.REGION];
				List<string> validRegions = new List<string> { "US", "EU" };
				if (string.IsNullOrWhiteSpace(region) || !validRegions.Contains(region.ToUpper()))
				{
					errors.Add($"Region must be one of the following values if provided: {string.Join(",", validRegions)}");
				}
			}
			else
			{
				_logger.LogTrace("Region not specified, using US default");
			}

			_logger.LogTrace("Checking the DNS validation settings.");
			string dnsValidationMethod = connectionInfo.ContainsKey(CertCentralConstants.Config.DNS_VALIDATION_METHOD) ? connectionInfo[CertCentralConstants.Config.DNS_VALIDATION_METHOD]?.ToString() : null;
			bool dnsValidationEnabled = connectionInfo.ContainsKey(CertCentralConstants.Config.DNS_VALIDATION_ENABLED)
				&& bool.TryParse(connectionInfo[CertCentralConstants.Config.DNS_VALIDATION_ENABLED]?.ToString(), out bool parsedDnsEnabled)
				&& parsedDnsEnabled;
			string dnsConfigError = GetDnsValidationConfigError(dnsValidationMethod, dnsValidationEnabled);
			if (dnsConfigError != null)
			{
				errors.Add(dnsConfigError);
			}

			CertCentralClient digiClient = new CertCentralClient(apiKey, region);
			ListDomainsResponse domains = digiClient.ListDomains(new ListDomainsRequest());
			_logger.LogDebug("Domain Status: " + domains.Status);
			if (domains.Status == CertCentralBaseResponse.StatusType.ERROR)
			{
				_logger.LogError($"Error from CertCentral client: {domains.Errors[0].message}");
				errors.Add("Error grabbing DigiCert domains. See log file for details.");
			}
			_logger.MethodExit(LogLevel.Trace);
			// We cannot proceed if there are any errors.
			if (errors.Any())
			{
				ThrowValidationException(errors);
			}
		}

		private void ThrowValidationException(List<string> errors)
		{
			string validationMsg = $"Validation errors:\n{string.Join("\n", errors)}";
			throw new AnyCAValidationException(validationMsg);
		}

		/// <summary>
		/// Validate product-level configuration fields
		/// </summary>
		/// <param name="productInfo"></param>
		/// <param name="connectionInfo"></param>
		/// <returns></returns>
		/// <exception cref="Exception"></exception>
		public async Task ValidateProductInfo(EnrollmentProductInfo productInfo, Dictionary<string, object> connectionInfo)
		{
			_logger.MethodEntry(LogLevel.Trace);
			// Set up.
			string productId = productInfo.ProductID;
			string apiKey = (string)connectionInfo[CertCentralConstants.Config.APIKEY];
			string region = "US";
			if (connectionInfo.ContainsKey(CertCentralConstants.Config.REGION))
			{
				var r = (string)connectionInfo[CertCentralConstants.Config.REGION];
				if (!string.IsNullOrWhiteSpace(r))
				{
					region = r;
				}
			}
			CertCentralClient client = new CertCentralClient(apiKey, region);

			// Get the available types and check that it's one of them.
			// We're doing this because to get the list of valid product IDs in a comment, the user must have at least one correct product/template mapping.
			// We therefore need to have some way of telling them what the valid product IDs are to begin with.
			CertificateTypesResponse productIdResponse = client.GetAllCertificateTypes();
			if (productIdResponse.Status != CertCentralBaseResponse.StatusType.SUCCESS)
			{
				throw new AnyCAValidationException($"The product types could not be retrieved from the server. The following errors occurred: {string.Join(" ", productIdResponse.Errors.Select(x => x.message))}");
			}

			// Get product and check if it exists.
			var product = productIdResponse.Products.FirstOrDefault(x => x.NameId.Equals(productId, StringComparison.InvariantCultureIgnoreCase));
			if (product == null)
			{
				throw new AnyCAValidationException($"The product ID '{productId}' does not exist. The following product IDs are valid: {string.Join(", ", productIdResponse.Products.Select(x => x.NameId))}");
			}

			// Get product ID details.
			CertificateTypeDetailsRequest detailsRequest = new CertificateTypeDetailsRequest(product.NameId);

			// For pulling product ID details, we use the Connection-level Division ID rather than the enrollment-level one.
			detailsRequest.ContainerId = null;
			if (connectionInfo.ContainsKey(CertCentralConstants.Config.DIVISION_ID))
			{
				string div = connectionInfo[CertCentralConstants.Config.DIVISION_ID].ToString();
				if (!string.IsNullOrWhiteSpace(div))
				{
					if (int.TryParse($"{div}", out int divId))
					{
						detailsRequest.ContainerId = divId;
					}
					else
					{
						throw new AnyCAValidationException($"Unable to parse division ID '{div}'. Check that this is a valid division ID.");
					}
				}
			}

			CertificateTypeDetailsResponse details = client.GetCertificateTypeDetails(detailsRequest);
			if (details.Errors.Any())
			{
				throw new AnyCAValidationException($"Validation of '{productId}' failed for the following reasons: {string.Join(" ", details.Errors.Select(x => x.message))}.");
			}

			if (!Constants.ProductTypes.SMIME_CERT.Contains(productInfo.ProductID, StringComparer.OrdinalIgnoreCase))
			{
				if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.CERT_TYPE))
				{
					var typeOfCert = (string)productInfo.ProductParameters[CertCentralConstants.Config.CERT_TYPE];
					if (!(typeOfCert.Equals("ssl") || typeOfCert.Equals("client")))
					{
						throw new AnyCAValidationException("Invalid Cert Type specified. Valid options are 'ssl' or 'client'");
					}
				}
			}

			bool clientAuth = false, kdc = false, intel = false;
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.INCLUDE_CLIENT_AUTH))
			{
				clientAuth = Convert.ToBoolean(productInfo.ProductParameters[CertCentralConstants.Config.INCLUDE_CLIENT_AUTH]);
			}
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.INCLUDE_KDC))
			{
				kdc = Convert.ToBoolean(productInfo.ProductParameters[CertCentralConstants.Config.INCLUDE_KDC]);
			}
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.INCLUDE_INTEL))
			{
				intel = Convert.ToBoolean(productInfo.ProductParameters[CertCentralConstants.Config.INCLUDE_INTEL]);
			}
			if ((clientAuth ? 1 : 0) + (kdc ? 1 : 0) + (intel ? 1 : 0) >= 2) // If more than one EKU option is selected
			{
				throw new AnyCAValidationException($"Unable to use more than one of: {CertCentralConstants.Config.INCLUDE_CLIENT_AUTH}, {CertCentralConstants.Config.INCLUDE_KDC}, or {CertCentralConstants.Config.INCLUDE_INTEL} in the same certificate.");
			}

			_logger.MethodExit(LogLevel.Trace);
		}


		/// <summary>
		/// Enrolls for a new certificate.
		/// </summary>
		/// <param name="client">The client that makes requests to DigiCert.</param>
		/// <param name="request">The request to order a certificate.</param>
		/// <param name="commonName">The common name.</param>
		/// <returns>The <see cref="EnrollmentResult"/> containing the result of the enrollment request</returns>
		private async Task<EnrollmentResult> NewCertificate(CertCentralClient client, OrderRequest request, string commonName, string dcvMethod)
		{
			_logger.LogTrace("Attempting to enroll for a certificate.");
			return await ExtractEnrollmentResult(client, client.OrderCertificate(request), commonName, dcvMethod);
		}

		private async Task<EnrollmentResult> NewSmimeCertificate(CertCentralClient client, OrderSmimeRequest request)
		{
			_logger.LogTrace("Attempting to enroll for a certificate.");
			return await ExtractSmimeEnrollmentResult(client, client.OrderSmimeCertificate(request));
		}


		/// <summary>
		/// Gets the enrollment result from an <see cref="OrderResponse"/> object.
		/// </summary>
		private async Task<EnrollmentResult> ExtractEnrollmentResult(CertCentralClient client, OrderResponse orderResponse, string commonName, string dcvMethod)
		{
			int status = 0;
			string statusMessage = null;
			string certificate = null;
			string caRequestID = null;
			Dictionary<string, string> context = new Dictionary<string, string>();

			if (orderResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
			{
				_logger.LogError($"Error from CertCentral client: {orderResponse.Errors.First().message}");

				status = (int)EndEntityStatus.FAILED;
				statusMessage = orderResponse.Errors[0].message;
			}
			else if (orderResponse.Status == CertCentralBaseResponse.StatusType.SUCCESS)
			{
				uint orderID = (uint)orderResponse.OrderId;
				ViewCertificateOrderResponse certificateOrderResponse = client.ViewCertificateOrder(new ViewCertificateOrderRequest(orderID));
				if (certificateOrderResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
				{
					string errorMessage = $"Order {orderID} was not found for rejection in CertCentral database";
					_logger.LogInformation(errorMessage);
					throw new Exception(errorMessage);
				}

				status = GetCertificateStatusFromCA(certificateOrderResponse.status, (int)orderID);

				// Get cert from response
				if (orderResponse.CertificateChain != null)
				{
					_logger.LogTrace($"Certificate for order {orderResponse.OrderId} was immediately issued");
					string certPem = orderResponse.CertificateChain.SingleOrDefault(c => c.SubjectCommonName.Equals(commonName, StringComparison.OrdinalIgnoreCase))?.PEM;
					if (string.IsNullOrEmpty(certPem))
					{
						_logger.LogWarning($"Order {orderResponse.OrderId} was for Common Name '{commonName}', but no certificate with that Common Name was returned");
					}

					certificate = certPem;
					caRequestID = orderResponse.OrderId.ToString() + "-" + orderResponse.CertificateId;
				}
				else if (orderResponse.CertificateId.HasValue)
				{
					_logger.LogTrace($"Certificate for order {orderResponse.OrderId} is being processed by DigiCert. Most likely a domain/organization requires further validation");
					if (!string.IsNullOrEmpty(orderResponse.DCVRandomValue))
					{
						if (!_config.DnsValidationEnabled)
						{
							_logger.LogTrace($"Automated DNS validation not enabled. Returning DCV token in enrollment context");
							// If no DCV method was specified, DigiCert chose one; use the method it reports for the order as the key
							context.Add(dcvMethod ?? certificateOrderResponse.dcv_method ?? "dcv-token", orderResponse.DCVRandomValue);
						}
						else
						{
							if (_domainValidatorFactory == null)
							{
								_logger.LogError($"Automated DNS validation enabled by the AnyCA Gateway did not inject an IDomainValidatorFactory.");
								throw new Exception($"DNS validation enabled but no DNS provider detected. Check your configuration");
							}
							string validType = "";
							if (string.Equals(dcvMethod, "dns-txt-token"))
								validType = "dns-01";
							else if (string.Equals(dcvMethod, "dns-cname-token"))
								validType = "cname";
							else
								throw new Exception($"For automated DNS validation, validation type must be either 'txt' or 'cname'");

							List<string> domains = new List<string>();
							domains.Add(certificateOrderResponse.certificate.common_name);
							domains.AddRange(certificateOrderResponse.certificate.dns_names);

							List<string> errors = new List<string>();
							foreach (var dom in domains)
							{
								IDomainValidator validator;
								try
								{
									validator = _domainValidatorFactory.ResolveDomainValidator(dom, validType);
								}
								catch (Exception ex)
								{
									errors.Add($"Failed to resolve DNS provider plugin for '{dom}' (validation type '{validType}'\nError: {ex.Message}");
									continue;
								}

								DomainValidationResult result = null;
								if (validType.Equals("dns-01"))
								{
									result = await validator.StageValidation(dom, orderResponse.DCVRandomValue, CancellationToken.None);
								}
								else
								{
									result = await validator.StageValidation("_dnsauth", $"{orderResponse.DCVRandomValue}.dcv.digicert.com", CancellationToken.None);
								}

								if (result == null || !result.Success)
								{
									var msg = result?.ErrorMessage ?? "unknown error";
									errors.Add($"Failed to publish DNS validation record for '{dom}': {msg}");
								}
								else
								{
									_logger.LogInformation($"Published DNS validation record for '{dom}'");
								}
							}

							// Newly published DNS records take time to propagate, so give DigiCert a few chances to see them
							// before giving up. If no record was published at all, waiting is pointless: check once, immediately.
							bool anyStaged = errors.Count < domains.Count;
							TimeSpan[] checkDelays = anyStaged ? DcvCheckDelays : new[] { TimeSpan.Zero };
							bool checkFailed = true;
							bool dcvPending = false;
							for (int attempt = 0; attempt < checkDelays.Length; attempt++)
							{
								if (checkDelays[attempt] > TimeSpan.Zero)
								{
									_logger.LogDebug($"Waiting {checkDelays[attempt].TotalSeconds}s for DNS propagation before check-dcv attempt {attempt + 1}/{checkDelays.Length} for order {orderID}");
									await Task.Delay(checkDelays[attempt], CancellationToken.None);
								}

								var dcvcheck = client.DVCheckDCV(new DVCheckDCVRequest((int)orderID));
								checkFailed = dcvcheck.Status == CertCentralBaseResponse.StatusType.ERROR;
								if (!checkFailed)
								{
									_logger.LogDebug($"check-dcv for order {orderID} returned dcv_status '{dcvcheck.dcv_status}', order_status '{dcvcheck.order_status}'");
								}
								// A successful HTTP response does not mean validation completed; DigiCert reports that in dcv_status and order_status.
								dcvPending = !checkFailed
									&& (string.Equals(dcvcheck.dcv_status, "pending", StringComparison.OrdinalIgnoreCase)
										|| string.Equals(dcvcheck.order_status, "pending", StringComparison.OrdinalIgnoreCase));

								// An error response is retried too: it may just mean DigiCert can't see the record yet.
								if (!checkFailed && !dcvPending)
								{
									break;
								}
							}

							if (checkFailed || dcvPending)
							{
								if (errors.Count > 0)
								{
									_logger.LogError($"Domain Validation Errors:\n{string.Join('\n', errors)}");
									string err = string.Join(';', errors);
									statusMessage = err;
								}
								else
								{
									string msg = $"Domain validation(s) still pending. Certificate will be picked up on future sync.";
									_logger.LogWarning(msg);
								}
								status = (int)EndEntityStatus.EXTERNALVALIDATION;
							}
							else
							{
								// Validation passed, but the cert may not be issued yet. Don't fail the enrollment if it can't be retrieved
								// now: the order exists and a later sync will pick the certificate up.
								var certChain = client.GetCertificateChain(new CertificateChainRequest(orderResponse.CertificateId.Value.ToString()));
								if (certChain.Status == CertCentralBaseResponse.StatusType.SUCCESS && certChain.Intermediates != null && certChain.Intermediates.Count > 0)
								{
									// Prefer the element matching the common name; otherwise the leaf is the first element (as in GetSingleRecord)
									certificate = (certChain.Intermediates.FirstOrDefault(c => string.Equals(c.SubjectCommonName, commonName, StringComparison.OrdinalIgnoreCase))
										?? certChain.Intermediates[0]).PEM;
								}
								else
								{
									_logger.LogWarning($"Domain validation passed for order {orderID}, but no certificate chain could be retrieved yet: {certChain.Errors?.FirstOrDefault()?.message ?? "empty chain"}. Certificate will be picked up on future sync.");
								}

								ViewCertificateOrderResponse newCertificateOrderResponse = client.ViewCertificateOrder(new ViewCertificateOrderRequest(orderID));
								if (newCertificateOrderResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
								{
									_logger.LogWarning($"Unable to re-read order {orderID} after domain validation: {newCertificateOrderResponse.Errors?.FirstOrDefault()?.message}");
									status = (int)EndEntityStatus.INPROCESS;
								}
								else
								{
									status = GetCertificateStatusFromCA(newCertificateOrderResponse.status, (int)orderID);
								}
							}
						}
						_logger.LogDebug($"Saving DCV token for order {orderResponse.OrderId}");
						DCVTokens[orderResponse.OrderId] = orderResponse.DCVRandomValue;
					}

					caRequestID = orderResponse.OrderId.ToString() + "-" + orderResponse.CertificateId;
				}
				else // We should really only get here if there is a misconfiguration (e.g. set up for approval in DigiCert)
				{
					_logger.LogWarning($"Order {orderResponse.OrderId} did not return a CertificateId. Manual intervention may be required");
					if (orderResponse.Requests.Any(x => x.Status == CertCentralConstants.Status.PENDING || x.Status == CertCentralConstants.Status.NEEDS_APPROVAL))
					{
						_logger.LogTrace($"Attempting to approve order '{orderResponse.OrderId}'.");

						// Attempt to update the request status.
						int requestId = int.Parse(orderResponse.Requests.FirstOrDefault(x => x.Status == CertCentralConstants.Status.PENDING || x.Status == CertCentralConstants.Status.NEEDS_APPROVAL).Id);
						UpdateRequestStatusRequest updateStatusRequest = new UpdateRequestStatusRequest(requestId, CertCentralConstants.Status.APPROVED);
						UpdateRequestStatusResponse updateStatusResponse = client.UpdateRequestStatus(updateStatusRequest);

						if (updateStatusResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
						{
							string errors = string.Join(" ", updateStatusResponse.Errors.Select(x => x.message));
							_logger.LogError($"The order '{orderResponse.OrderId}' could not be approved: '{errors}");

							caRequestID = orderResponse.OrderId.ToString();
							if (updateStatusResponse.Errors.Any(x => x.code == "access_denied|invalid_approver"))
							{
								status = (int)EndEntityStatus.EXTERNALVALIDATION;
								statusMessage = errors;
							}
							else
							{
								status = (int)EndEntityStatus.EXTERNALVALIDATION;
								statusMessage = $"Approval of order '{orderResponse.OrderId}' failed. Check the gateway logs for more details.";
							}
						}
						else // If the request was successful, we attempt to retrieve the certificate.
						{
							ViewCertificateOrderResponse order = client.ViewCertificateOrder(new ViewCertificateOrderRequest((uint)orderResponse.OrderId));

							// We don't worry about failures here, since the sync will update the cert if we can't get it right now for some reason.
							if (order.Status != CertCentralBaseResponse.StatusType.ERROR)
							{
								caRequestID = $"{order.id}-{order.certificate.id}";
								try
								{
									AnyCAPluginCertificate connCert = await GetSingleRecord($"{order.id}-{order.certificate.id}");
									certificate = connCert.Certificate;
									status = connCert.Status;
									statusMessage = $"Post-submission approval of order {order.id} returned success";
								}
								catch (Exception getRecordEx)
								{
									_logger.LogWarning($"Unable to retrieve certificate {order.certificate.id} for order {order.id}: {getRecordEx.Message}");
									status = (int)EndEntityStatus.INPROCESS;
									statusMessage = $"Post-submission approval of order {order.id} was successful, but pickup failed";
								}
							}
						}
					}
					else
					{
						_logger.LogWarning("The request disposition is for this enrollment could not be determined.");
						throw new Exception($"The request disposition is for this enrollment could not be determined.");
					}
				}
			}
			return new EnrollmentResult
			{
				CARequestID = caRequestID,
				Certificate = certificate,
				Status = status,
				StatusMessage = statusMessage,
				EnrollmentContext = context
			};
		}

		private async Task<EnrollmentResult> ExtractSmimeEnrollmentResult(CertCentralClient client, OrderResponse orderResponse)
		{
			int status = 0;
			string statusMessage = null;
			string certificate = null;
			string caRequestID = null;

			if (orderResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
			{
				_logger.LogError($"Error from CertCentral client: {orderResponse.Errors.First().code}: {orderResponse.Errors.First().message}");

				status = (int)EndEntityStatus.FAILED;
				statusMessage = orderResponse.Errors[0].message;
			}
			else if (orderResponse.Status == CertCentralBaseResponse.StatusType.SUCCESS)
			{
				uint orderID = (uint)orderResponse.OrderId;
				ViewCertificateOrderResponse certificateOrderResponse = client.ViewCertificateOrder(new ViewCertificateOrderRequest(orderID));
				if (certificateOrderResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
				{
					string errorMessage = $"Order {orderID} was not found for rejection in CertCentral database";
					_logger.LogInformation(errorMessage);
					throw new Exception(errorMessage);
				}

				status = GetCertificateStatusFromCA(certificateOrderResponse.status, (int)orderID);

				ViewCertificateOrderResponse order = client.ViewCertificateOrder(new ViewCertificateOrderRequest((uint)orderResponse.OrderId));

				// We don't worry about failures here, since the sync will update the cert if we can't get it right now for some reason.
				if (order.Status != CertCentralBaseResponse.StatusType.ERROR)
				{
					caRequestID = $"{order.id}-{order.certificate.id}";
					try
					{
						AnyCAPluginCertificate connCert = await GetSingleRecord($"{order.id}-{order.certificate.id}");
						certificate = connCert.Certificate;
						status = connCert.Status;
						statusMessage = $"Post-submission approval of order {order.id} returned success";
					}
					catch (Exception getRecordEx)
					{
						_logger.LogWarning($"Unable to retrieve certificate {order.certificate.id} for order {order.id}: {getRecordEx.Message}");
						status = (int)EndEntityStatus.INPROCESS;
						statusMessage = $"Post-submission approval of order {order.id} was successful, but pickup failed";
					}
				}
			}
			return new EnrollmentResult
			{
				CARequestID = caRequestID,
				Certificate = certificate,
				Status = status,
				StatusMessage = statusMessage
			};
		}

		/// <summary>
		/// Convert DigiCert status string into a EndEntityStatus code
		/// </summary>
		/// <param name="status"></param>
		/// <param name="orderId"></param>
		/// <returns></returns>
		private int GetCertificateStatusFromCA(string status, int orderId)
		{
			switch (status)
			{
				case "issued":
				case "approved":
				case "expired":
					return (int)EndEntityStatus.GENERATED;

				case "processing":
				case "reissue_pending":
				case "pending": // Pending from DigiCert means it will be issued after validation
				case "waiting_pickup":
					return (int)EndEntityStatus.EXTERNALVALIDATION;

				case "denied":
				case "rejected":
				case "canceled":
					return (int)EndEntityStatus.FAILED;

				case "revoked":
					return (int)EndEntityStatus.REVOKED;

				case "needs_approval": // This indicates that the request has to be approved through DigiCert, which is a misconfiguration
					_logger.LogWarning($"Order {orderId} needs to be approved in the DigiCert portal prior to issuance");
					return (int)EndEntityStatus.EXTERNALVALIDATION;

				default:
					_logger.LogError($"Order {orderId} has unexpected status {status}");
					throw new Exception($"Order {orderId} has unknown status {status}");
			}
		}

		/// <summary>
		/// Get the list of reissues for a given order
		/// </summary>
		/// <param name="digiClient"></param>
		/// <param name="orderId"></param>
		/// <returns></returns>
		/// <exception cref="Exception"></exception>
		private List<StatusOrder> GetReissues(CertCentralClient digiClient, int orderId)
		{
			_logger.LogTrace($"Getting Reissues for order {orderId}");
			List<string> reqIds = new List<string>();
			List<StatusOrder> reissueCerts = new List<StatusOrder>();
			ListReissueResponse reissueResponse = digiClient.ListReissues(new ListReissueRequest(orderId));
			if (reissueResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
			{
				Error error = reissueResponse.Errors[0];
				_logger.LogError($"Error in retrieving reissues for order {orderId}");
				throw new Exception($"DigiCert CertCentral Web Service returned {error.code} - {error.message} to retrieve all rows");
			}
			if (reissueResponse.certificates?.Count > 0)
			{
				foreach (CertificateOrder reissueCert in reissueResponse.certificates)
				{
					StatusOrder reissueStatusOrder = new StatusOrder
					{
						order_id = orderId,
						certificate_id = reissueCert.id,
						status = reissueCert.status,
						serialNum = reissueCert.serial_number
					};
					reissueCerts.Add(reissueStatusOrder);
				}
			}

			return reissueCerts;
		}

		/// <summary>
		/// Get the list of duplicate certs for a given order
		/// </summary>
		/// <param name="digiClient"></param>
		/// <param name="orderId"></param>
		/// <returns></returns>
		/// <exception cref="Exception"></exception>
		private List<StatusOrder> GetDuplicates(CertCentralClient digiClient, int orderId)
		{
			_logger.LogTrace($"Getting Duplicates for order {orderId}");
			List<StatusOrder> dupeCerts = new List<StatusOrder>();
			ListDuplicatesResponse duplicateResponse = digiClient.ListDuplicates(new ListDuplicatesRequest(orderId));
			if (duplicateResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
			{
				Error error = duplicateResponse.Errors[0];
				_logger.LogError($"Error in retrieving duplicates for order {orderId}");
				throw new Exception($"DigiCert CertCentral Web Service returned {error.code} - {error.message} to retreive all rows");
			}
			if (duplicateResponse.certificates?.Count > 0)
			{
				foreach (CertificateOrder dupeCert in duplicateResponse.certificates)
				{
					StatusOrder dupeStatusOrder = new StatusOrder
					{
						order_id = orderId,
						certificate_id = dupeCert.id,
						status = dupeCert.status,
						serialNum = dupeCert.serial_number
					};
					dupeCerts.Add(dupeStatusOrder);
				}
			}

			return dupeCerts;
		}

		/// <summary>
		/// Get the revocation date tied to a certificate order.
		/// </summary>
		/// <param name="order">The order we seek the revocation date for.</param>
		/// <returns></returns>
		private DateTime? GetRevocationDate(ViewCertificateOrderResponse order)
		{
			if (order.Status != CertCentralBaseResponse.StatusType.SUCCESS)
			{
				_logger.LogWarning($"Could not retrieve the revocation date for order '{order.id}'. This may cause problems syncing with Command.");
				return null;
			}

			RequestSummary revokeRequest = order.requests.FirstOrDefault(x => x.type.Equals("revoke", StringComparison.OrdinalIgnoreCase) &&
				"approved".Equals(x.status, StringComparison.OrdinalIgnoreCase));
			if (revokeRequest == null)
			{
				if ("revoked".Equals(order.status, StringComparison.OrdinalIgnoreCase))
				{
					_logger.LogWarning($"Order '{order.id}' is revoked, but lacks a revoke request and revocation date. This may cause problems syncing with Command.");
				}

				return null;
			}

			return revokeRequest.date;
		}

		/// <summary>
		/// Renews a certificate.
		/// </summary>
		/// <param name="client">The client used to contact DigiCert.</param>
		/// <param name="request">The <see cref="OrderRequest"/>.</param>
		/// <param name="enrollmentProductInfo">Information about the DigiCert product this certificate uses.</param>
		/// <returns></returns>
		private async Task<EnrollmentResult> Reissue(CertCentralClient client, EnrollmentProductInfo enrollmentProductInfo, string caRequestId, string commonName, string csr, List<string> dnsNames, string signatureHash, string caCertId, string dcvMethod)
		{
			CheckProductExistence(enrollmentProductInfo.ProductID);

			// Get order ID
			_logger.LogTrace("Attempting to parse the order ID from the AnyGateway certificate.");
			uint orderId = 0;
			try
			{
				orderId = uint.Parse(caRequestId.Split('-').First());
			}
			catch (Exception e)
			{
				throw new Exception($"There was an error parsing the order ID from the certificate: {e.Message}", e);
			}

			// Reissue certificate.
			ReissueRequest reissueRequest = new ReissueRequest(orderId)
			{
				Certificate = new CertificateReissueRequest
				{
					CommonName = commonName,
					CSR = csr,
					DnsNames = dnsNames,
					SignatureHash = signatureHash,
					CACertID = caCertId
				},
				// Setting SkipApproval to true to allow certificate id to return a value. See DigiCert documentation on Reissue API call for more info.
				SkipApproval = true
			};

			_logger.LogTrace("Attempting to reissue certificate.");
			return await ExtractEnrollmentResult(client, client.ReissueCertificate(reissueRequest), commonName, dcvMethod);
		}

		/// <summary>
		/// Duplicates a certificate.
		/// </summary>
		/// <param name="client">The client used to contact DigiCert.</param>
		/// <param name="request">The <see cref="OrderRequest"/>.</param>
		/// <param name="enrollmentProductInfo">Information about the DigiCert product this certificate uses.</param>
		/// <returns></returns>
		private async Task<EnrollmentResult> Duplicate(CertCentralClient client, EnrollmentProductInfo enrollmentProductInfo, string caRequestId, string commonName, string csr, List<string> dnsNames, string signatureHash, string caCertId, string dcvMethod)
		{
			CheckProductExistence(enrollmentProductInfo.ProductID);

			// Get order ID
			_logger.LogTrace("Attempting to parse the order ID from the AnyGateway certificate.");
			uint orderId = 0;
			try
			{
				orderId = uint.Parse(caRequestId.Split('-').First());
			}
			catch (Exception e)
			{
				throw new Exception($"There was an error parsing the order ID from the certificate: {e.Message}", e);
			}

			// Duplicate certificate.
			DuplicateRequest duplicateRequest = new DuplicateRequest(orderId)
			{
				Certificate = new CertificateDuplicateRequest
				{
					CommonName = commonName,
					CSR = csr,
					DnsNames = dnsNames,
					SignatureHash = signatureHash,
					CACertID = caCertId
				}
			};

			_logger.LogTrace("Attempting to duplicate certificate.");
			return await ExtractEnrollmentResult(client, client.DuplicateCertificate(duplicateRequest), commonName, dcvMethod);
		}

		/// <summary>
		/// Verify that the given product ID is valid
		/// </summary>
		/// <param name="productId"></param>
		/// <exception cref="Exception"></exception>
		private void CheckProductExistence(string productId)
		{
			// Check that the product type is still valid.
			_logger.LogTrace($"Checking that the product '{productId}' exists.");
			CertCentralCertType productType = CertCentralCertType.GetAllTypes(_config).FirstOrDefault(x => x.ProductCode.Equals(productId, StringComparison.InvariantCultureIgnoreCase));
			if (productType == null)
			{
				throw new Exception($"The product type '{productId}' does not exist.");
			}
		}

		/// <summary>
		/// Renews a certificate.
		/// </summary>
		/// <param name="client">The client used to contact DigiCert.</param>
		/// <param name="request">The <see cref="OrderRequest"/>.</param>
		/// <param name="enrollmentProductInfo">Information about the DigiCert product this certificate uses.</param>
		/// <returns></returns>
		private async Task<EnrollmentResult> Renew(CertCentralClient client, OrderRequest request, EnrollmentProductInfo enrollmentProductInfo, string caRequestId, string commonName, string dcvMethod)
		{
			CheckProductExistence(enrollmentProductInfo.ProductID);

			int orderId = 0;
			_logger.LogTrace("Parsing the order ID from the database certificate.");
			try
			{
				orderId = int.Parse(caRequestId.Split('-').First());
			}
			catch (Exception e)
			{
				throw new Exception($"There was an error parsing the order ID from the certificate: {e.Message}", e);
			}

			request.RenewalOfOrderId = orderId;

			_logger.LogTrace($"Attempting to renew certificate with order id {orderId}.");
			return await ExtractEnrollmentResult(client, client.OrderCertificate(request), commonName, dcvMethod);
		}

		private async Task<EnrollmentResult> RenewSmime(CertCentralClient client, OrderSmimeRequest request, EnrollmentProductInfo enrollmentProductInfo, string caRequestId)
		{
			CheckProductExistence(enrollmentProductInfo.ProductID);

			int orderId = 0;
			_logger.LogTrace("Parsing the order ID from the database certificate.");
			try
			{
				orderId = int.Parse(caRequestId.Split('-').First());
			}
			catch (Exception e)
			{
				throw new Exception($"There was an error parsing the order ID from the certificate: {e.Message}", e);
			}

			request.RenewalOfOrderId = orderId;

			_logger.LogTrace($"Attempting to renew certificate with order id {orderId}.");
			return await ExtractSmimeEnrollmentResult(client, client.OrderSmimeCertificate(request));
		}

		string FormatSyncDate(DateTime? syncTime)
		{
			string date = syncTime.Value.Year + "-" + syncTime.Value.Month + "-" + syncTime.Value.Day;
			string time = syncTime.Value.TimeOfDay.Hours + ":" + syncTime.Value.TimeOfDay.Minutes + ":" + syncTime.Value.TimeOfDay.Seconds;
			return date + "+" + time;
		}

		/// <summary>
		/// Get all of the certs for a given order, including reissues and duplicates, in CAConnectorCertificate form
		/// </summary>
		/// <param name="caRequestID"></param>
		/// <returns></returns>
		private List<AnyCAPluginCertificate> GetAllConnectorCertsForOrder(string caRequestID, List<string> caFilterIds, List<string> divIds, List<string> productIds)
		{
			_logger.MethodEntry(LogLevel.Trace);
			// Split ca request id into order and cert id
			string[] idParts = caRequestID.Split('-');
			int orderId = Int32.Parse(idParts.First());
			string certId = idParts.Last();
			int certIdInt = Int32.Parse(certId);

			// Get status of cert and the cert itself from Digicert
			CertCentralClient client = CertCentralClientUtilities.BuildCertCentralClient(_config);
			ViewCertificateOrderResponse orderResponse = client.ViewCertificateOrder(new ViewCertificateOrderRequest((uint)orderId));

			if (caFilterIds != null && caFilterIds.Count > 0 && !caFilterIds.Contains(orderResponse.certificate.ca_cert.Id.ToUpper()))
			{
				_logger.LogTrace($"Found order ID {orderId} that does not match SyncCAFilter. CA ID: {orderResponse.certificate.ca_cert.Id} Skipping...");
				return null;
			}
			if (divIds != null && divIds.Count > 0 && !divIds.Contains(orderResponse.container.Id.ToString()))
			{
				_logger.LogTrace($"Found order ID {orderId} that does not match Division filter. Division ID: {orderResponse.container.Id.ToString()} Skipping...");
				return null;
			}
			if (productIds != null && productIds.Count > 0 && !productIds.Contains(orderResponse.product.name_id.ToString()))
			{
				_logger.LogTrace($"Found order ID {orderId} that does not match Product filter. Product ID: {orderResponse.product.name_id.ToString()} Skipping...");
				return null;
			}

			var orderCerts = GetAllCertsForOrder(orderId, orderResponse);

			List<AnyCAPluginCertificate> certList = new List<AnyCAPluginCertificate>();
			List<string> pemList = new List<string>();

			foreach (var cert in orderCerts)
			{
				try
				{
					string certificate = null;
					string caReqId = cert.order_id + "-" + cert.certificate_id;
					int status = GetCertificateStatusFromCA(cert.status, orderId);
					if (status == (int)EndEntityStatus.GENERATED || status == (int)EndEntityStatus.REVOKED)
					{
						// We have a status where there may be a cert to download, try to download it
						CertificateChainResponse certificateChainResponse = client.GetCertificateChain(new CertificateChainRequest($"{cert.certificate_id}"));
						if (certificateChainResponse.Status == CertCentralBaseResponse.StatusType.SUCCESS)
						{
							if (certificateChainResponse.Intermediates == null || certificateChainResponse.Intermediates.Count == 0)
							{
								throw new Exception($"DigiCert returned an empty certificate chain for certificate {cert.certificate_id} on order {orderId}.");
							}
							certificate = certificateChainResponse.Intermediates[0].PEM;
						}
						else
						{
							throw new Exception($"Unexpected error downloading certificate {certId} for order {orderId}: {certificateChainResponse.Errors.FirstOrDefault()?.message}");
						}
					}
					//Another check for duplicate PEMs to get arround issue with DigiCert API returning incorrect data sometimes on reissued/duplicate certs
					if (certificate != null && pemList.Contains(certificate))
					{
						_logger.LogWarning($"Found duplicate PEM for ID {caReqId}. Skipping...");
						continue;
					}
					if (certificate != null)
					{
						pemList.Add(certificate);
					}
					var connCert = new AnyCAPluginCertificate
					{
						CARequestID = caReqId,
						Certificate = certificate,
						Status = status,
						ProductID = orderResponse.product.name_id,
						RevocationDate = GetRevocationDate(orderResponse)
					};
					certList.Add(connCert);
				}
				catch (Exception ex)
				{
					_logger.LogWarning($"Error processing cert {cert.order_id}-{cert.certificate_id}: {ex.Message}. Skipping record.");
				}
			}
			return certList;
		}

		/// <summary>
		/// Get all of the certs for a given order, including reissues and duplicates, in StatusOrder form
		/// </summary>
		/// <param name="orderId"></param>
		/// <returns></returns>
		/// <exception cref="COMException"></exception>
		private List<StatusOrder> GetAllCertsForOrder(int orderId, ViewCertificateOrderResponse existingOrderResponse = null)
		{
			CertCentralClient client = CertCentralClientUtilities.BuildCertCentralClient(_config);

			// If the caller provides an existing order response, reuse that to save the API call.
			ViewCertificateOrderResponse orderResponse =  existingOrderResponse ?? client.ViewCertificateOrder(new ViewCertificateOrderRequest((uint)orderId));
			if (orderResponse.Status == CertCentralBaseResponse.StatusType.ERROR)
			{
				string errorMessage = String.Format("Request {0} was not found in CertCentral database or is not valid", orderId);
				_logger.LogInformation(errorMessage);
				throw new COMException(errorMessage, HRESULTs.PROP_NOT_FOUND);
			}
			List<StatusOrder> reissueCerts = new List<StatusOrder>(), dupeCerts = new List<StatusOrder>();
			try
			{
				reissueCerts = GetReissues(client, orderId);
			}
			catch { }
			try
			{
				dupeCerts = GetDuplicates(client, orderId);
			}
			catch { }

			var orderStatusString = (string.IsNullOrEmpty(orderResponse.certificate.status)) ? orderResponse.status : orderResponse.certificate.status;
			StatusOrder primary = new StatusOrder
			{
				order_id = orderId,
				certificate_id = orderResponse.certificate.id,
				status = orderStatusString,
				serialNum = orderResponse.certificate.serial_number
			};
			List<StatusOrder> orderCerts = new List<StatusOrder>
			{
				primary
			};
			if (reissueCerts?.Count > 0)
			{
				orderCerts.AddRange(reissueCerts);
			}
			if (dupeCerts?.Count > 0)
			{
				orderCerts.AddRange(dupeCerts);
			}
			List<StatusOrder> retCerts = new List<StatusOrder>();
			List<string> reqIds = new List<string>();
			List<string> serNums = new List<string>();
			foreach (var cert in orderCerts)
			{
				string req = $"{cert.order_id}-{cert.certificate_id}";

				// Listing reissues/duplicates can also return the primary certificate. This check insures that only one copy of the primary certificate gets added to the sync list.
				if (!reqIds.Contains(req))
				{
					// This is actually caused by an issue in the DigiCert API. For some orders (but not all), retrieving the reissued/duplicate certificates on an order
					// instead just retrieves multiple copies of the primary certificate on that order. Since the gateway database must have unique certificates
					// (serial number column is unique), we work around this by only syncing the primary cert in these cases. Other orders that correctly retrieve the
					// reissued/duplicate certificates will pass this check.
					if (!serNums.Contains(cert.serialNum))
					{
						reqIds.Add(req);
						retCerts.Add(cert);
						serNums.Add(cert.serialNum);
					}
					else
					{
						_logger.LogWarning($"Duplicate certificate serial numbers found. Only one will be synced. Order ID: {cert.order_id}");
					}
				}
			}
			return retCerts;
		}

		private EnrollmentResult EnrollForSmimeCert(string csr, string subject, Dictionary<string, string[]> san, EnrollmentProductInfo productInfo, EnrollmentType enrollmentType)
		{
			_logger.MethodEntry(LogLevel.Debug);

			//Validate fields
			string cnIndic = "";
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.COMMON_NAME_INDICATOR))
			{
				cnIndic = productInfo.ProductParameters[CertCentralConstants.Config.COMMON_NAME_INDICATOR].ToString();
			}
			List<string> validIndicators = new List<string>() { "email_address", "given_name_surname", "pseudonym", "organization_name" };
			// Valid value only required for secure_email_sponsor and secure_email_organization
			if (!validIndicators.Contains(cnIndic, StringComparer.OrdinalIgnoreCase))
			{
				if (!productInfo.ProductID.Equals("secure_email_mailbox"))
				{
					throw new Exception($"Invalid CommonNameIndicator provided. Valid values are: {string.Join(',', validIndicators)}");
				}
			}

			string profile = null;
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.PROFILE_TYPE))
			{
				profile = productInfo.ProductParameters[CertCentralConstants.Config.PROFILE_TYPE].ToString();

				// Only validate if value provided
				if (!string.IsNullOrEmpty(profile))
				{
					List<string> validProfiles = new List<string>() { "strict", "multipurpose" };
					if (!validProfiles.Contains(profile, StringComparer.OrdinalIgnoreCase))
					{
						throw new Exception($"Invalid profile type provided. Valid values are: strict, multipurpose");
					}
				}
				else
				{
					profile = null;
				}
			}

			if (cnIndic.Equals("given_name_surname", StringComparison.OrdinalIgnoreCase))
			{
				string first = "", last = "";
				if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.FIRST_NAME))
				{
					first = productInfo.ProductParameters[CertCentralConstants.Config.FIRST_NAME].ToString();
				}
				if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.LAST_NAME))
				{
					last = productInfo.ProductParameters[CertCentralConstants.Config.LAST_NAME].ToString();
				}

				if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(last))
				{
					throw new Exception($"Both First and Last Name are required fields when CommonNameIndicator is given_name_surname");
				}
			}
			else if (cnIndic.Equals("pseudonym", StringComparison.OrdinalIgnoreCase))
			{
				string pseu = "";
				if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.PSEUDONYM))
				{
					pseu = productInfo.ProductParameters[CertCentralConstants.Config.PSEUDONYM].ToString();
				}

				if (string.IsNullOrEmpty(pseu))
				{
					throw new Exception($"Pseudonym is required when CommonNameIndicator is pseudonym");
				}
			}

			string usage = "";
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.SMIME_USAGE))
			{
				usage = productInfo.ProductParameters[CertCentralConstants.Config.SMIME_USAGE].ToString();
			}
			if (string.IsNullOrEmpty(usage))
			{
				throw new AnyCAValidationException($"UsageDesignation is required.");
			}
			else
			{
				List<string> validUsage = new List<string>() { "signing", "key_management", "dual_use" };
				if (!validUsage.Contains(usage, StringComparer.OrdinalIgnoreCase))
				{
					throw new Exception($"Invalid UsageDesignation. Valid values are: {string.Join(',', validUsage)}");
				}
			}

			CertCentralCertType certType = CertCentralCertType.GetAllTypes(_config).FirstOrDefault(x => x.ProductCode.Equals(productInfo.ProductID));
			OrderSmimeRequest orderRequest = new OrderSmimeRequest(certType);

			var days = 365;
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.LIFETIME) && !string.IsNullOrEmpty(productInfo.ProductParameters[CertCentralConstants.Config.LIFETIME]))
			{
				days = int.Parse(productInfo.ProductParameters[CertCentralConstants.Config.LIFETIME]);
			}
			int validityYears = 0;
			DateTime? customExpirationDate = null;
			switch (days)
			{
				case 365:
				case 730:
				case 1095:
					validityYears = days / 365;
					break;
				default:
					customExpirationDate = DateTime.Now.AddDays(days);
					break;
			}

			X509Name subjectParsed = null;
			string commonName = null, organization = null;
			try
			{
				subjectParsed = new X509Name(subject);
				commonName = subjectParsed.GetValueList(X509Name.CN).Cast<string>().LastOrDefault();
				organization = subjectParsed.GetValueList(X509Name.O).Cast<string>().LastOrDefault();
			}
			catch (Exception) { }

			var cnIndicator = productInfo.ProductParameters[Constants.Config.COMMON_NAME_INDICATOR];
			_logger.LogTrace($"Using Common Name Indicator: {cnIndicator}");
			List<string> emails = new List<string>();
			if (productInfo.ProductID.Equals("secure_email_mailbox", StringComparison.OrdinalIgnoreCase))
			{
				cnIndicator = "email_address";
			}
			if (cnIndicator.Equals("email_address", StringComparison.OrdinalIgnoreCase))
			{
				emails.Add(commonName);
			}

			// Convert to case-insensitive dictionary
			Dictionary<string, string[]> sandict = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
			foreach (var s in san)
			{
				sandict.Add(s.Key, s.Value);
			}


			if (sandict.ContainsKey("Email"))
			{
				emails.AddRange(san["Email"]);
			}
			if (sandict.ContainsKey("Rfc822Name"))
			{
				emails.AddRange(san["Rfc822Name"]);
			}

			if (productInfo.ProductParameters.TryGetValue(CertCentralConstants.RequestAttributes.ORGANIZATION_NAME, out string orgName))
			{
				// If org name is provided as a parameter, it overrides whatever is in the CSR
				if (!string.IsNullOrEmpty(orgName))
				{
					organization = orgName;
				}
			}

			CertCentralClient client = CertCentralClientUtilities.BuildCertCentralClient(_config);
			int? organizationId = null;
			if (organization == null)
			{
				throw new Exception("No organization provided in either subject or attributes, unable to enroll");
			}

			ListOrganizationsResponse organizations = client.ListOrganizations(new ListOrganizationsRequest());
			if (organizations.Status == CertCentralBaseResponse.StatusType.ERROR)
			{
				_logger.LogError($"Error from CertCentral client: {organizations.Errors.First().message}");
			}

			Organization org = organizations.Organizations.FirstOrDefault(x => x.Name.Equals(organization, StringComparison.OrdinalIgnoreCase));
			if (org != null)
			{
				organizationId = org.Id;
			}
			else
			{
				throw new Exception($"Organization '{organization}' is invalid for this account, please check name");
			}

			// Process metadata fields
			orderRequest.CustomFields = new List<MetadataField>();
			var metadataResponse = client.ListMetadata(new ListMetadataRequest());
			if (metadataResponse.MetadataFields != null && metadataResponse.MetadataFields.Count > 0)
			{
				var metadata = metadataResponse.MetadataFields.Where(m => m.Active).ToList();
				_logger.LogTrace($"Found {metadata.Count()} active metadata fields in the account");
				foreach (var field in metadata)
				{
					// See if the field has been provided in the request
					if (productInfo.ProductParameters.TryGetValue(field.Label, out string fieldValue))
					{
						_logger.LogTrace($"Found {field.Label} in the request, adding...");
						orderRequest.CustomFields.Add(new MetadataField() { MetadataId = field.Id, Value = fieldValue });
					}
				}
			}

			// Get Division ID (if present)
			if (productInfo.ProductParameters.ContainsKey(CertCentralConstants.Config.ENROLL_DIVISION_ID) && !string.IsNullOrEmpty(productInfo.ProductParameters[CertCentralConstants.Config.ENROLL_DIVISION_ID]))
			{
				orderRequest.Container = new CertificateOrderContainer();
				orderRequest.Container.Id = int.Parse(productInfo.ProductParameters[CertCentralConstants.Config.ENROLL_DIVISION_ID]);
				_logger.LogTrace($"Using division ID: {orderRequest.Container.Id}");
			}

			// Get CA Cert ID (if present)
			string caCertId = null;
			if (productInfo.ProductParameters.ContainsKey("CACertId") && !string.IsNullOrEmpty(productInfo.ProductParameters["CACertId"]))
			{
				caCertId = (string)productInfo.ProductParameters["CACertId"];
				_logger.LogTrace($"Using CACertID: {caCertId}");
			}

			if (customExpirationDate != null)
			{
				orderRequest.CustomExpirationDate = customExpirationDate;
			}
			else
			{
				orderRequest.ValidityYears = validityYears;
			}
			orderRequest.Certificate.Emails = emails;
			orderRequest.Certificate.CSR = csr;
			orderRequest.Certificate.SignatureHash = certType.signatureAlgorithm;
			orderRequest.Certificate.CACertID = caCertId;
			orderRequest.SetOrganization(organizationId);
			//If profile type is not provided, use the default on the digicert product configuration
			if (!string.IsNullOrEmpty(profile))
			{
				orderRequest.Certificate.ProfileType = profile;
			}		
			orderRequest.Certificate.CommonNameIndicator = cnIndicator;
			if (productInfo.ProductID.Equals("secure_email_sponsor", StringComparison.OrdinalIgnoreCase))
			{
				if (cnIndicator.Equals("given_name_surname", StringComparison.OrdinalIgnoreCase))
				{
					orderRequest.Certificate.Individual.FirstName = productInfo.ProductParameters[Constants.Config.FIRST_NAME];
					orderRequest.Certificate.Individual.LastName = productInfo.ProductParameters[Constants.Config.LAST_NAME];
				}
				else if (cnIndicator.Equals("pseudonym", StringComparison.OrdinalIgnoreCase))
				{
					orderRequest.Certificate.Individual.Pseudonym = productInfo.ProductParameters[Constants.Config.PSEUDONYM];
				}
			}
			orderRequest.Certificate.UsageDesignation.PrimaryUsage = productInfo.ProductParameters[Constants.Config.SMIME_USAGE];

			if (cnIndicator.Equals("email_address", StringComparison.OrdinalIgnoreCase))
			{
				orderRequest.Subject.IncludeEmail = true;
			}
			else if (cnIndicator.Equals("given_name_surname", StringComparison.OrdinalIgnoreCase))
			{
				orderRequest.Subject.IncludeGivenName = true;
			}
			else if (cnIndicator.Equals("pseudonym", StringComparison.OrdinalIgnoreCase))
			{
				orderRequest.Subject.IncludePseudonym = true;
			}

			orderRequest.DCVMethod = "email";

			string priorCertSnString = null;
			string priorCertReqID = null;
			if (enrollmentType == EnrollmentType.RenewOrReissue)
			{
				enrollmentType = EnrollmentType.Renew;
			}

			if (enrollmentType == EnrollmentType.Renew)
			{
				priorCertSnString = productInfo.ProductParameters["PriorCertSN"];
				priorCertReqID = _certificateDataReader.GetRequestIDBySerialNumber(priorCertSnString).Result;
				if (string.IsNullOrEmpty(priorCertReqID))
				{
					throw new Exception($"No certificate with serial number '{priorCertSnString}' could be found.");
				}
			}

			orderRequest.SkipApproval = true;

			switch (enrollmentType)
			{
				case EnrollmentType.New:
					return NewSmimeCertificate(client, orderRequest).Result;

				case EnrollmentType.Renew:
					return RenewSmime(client, orderRequest, productInfo, priorCertReqID).Result;

				default:
					throw new Exception($"The enrollment type '{enrollmentType}' is invalid for this cert type.");
			}
		}
	}
}
