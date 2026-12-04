export interface ExtractedPageJd {
  text: string;
  url: string;
  title: string;
  positionHint?: string;
  companyHint?: string;
  locationHint?: string;
  isClosed?: boolean;
  closedReason?: string;
  error?: string;
}

export interface JobApplication {
  id: number;
  jobHash: string;
  company: string;
  position: string;
  location?: string | null;
  recruiter?: string | null;
  dateGenerated: string;
  cvFileName: string;
  cvPath: string;
  cvCompressedBytes?: number;
  hasCvPdf?: boolean;
  coverLetterFileName: string;
  coverLetterPath: string;
  coverLetterCompressedBytes?: number;
  hasCoverLetterPdf?: boolean;
  folderDirectory: string;
  status: string;
  submissionDateTime?: string | null;
  jobDescription?: string | null;
  jobDescriptionCompressedBytes?: number;
  hasJobDescription?: boolean;
  jobDescriptionPath?: string | null;
  sourceUrl?: string | null;
  rawJobDescription?: string | null;
  createdAt: string;
}

export interface JobDescriptionResponse {
  success: boolean;
  id?: number;
  company?: string;
  position?: string;
  location?: string | null;
  recruiter?: string | null;
  dateGenerated?: string;
  sourceUrl?: string | null;
  jobDescriptionPath?: string | null;
  jobDescription?: string;
  error?: string;
  errorCode?: string;
}

export interface RestrictionViolation {
  category: string;
  rule: string;
  detail: string;
}

export interface MissingRequirement {
  type: string;
  item: string;
  detail: string;
}

export interface PostJobResponse {
  success: boolean;
  errorCode?: string;
  error?: string;
  detail?: string;
  title?: string;
  applicationId?: number;
  company?: string | null;
  position?: string | null;
  location?: string | null;
  recruiter?: string | null;
  dateGenerated?: string;
  folder?: string;
  cvPdf?: string;
  coverLetterPdf?: string;
  cvFileName?: string;
  coverLetterFileName?: string;
  status?: string;
  submissionDateTime?: string;
  isDuplicate?: boolean;
  isClosed?: boolean;
  existingRecordId?: number | null;
  missingFields?: string[] | null;
  restrictionViolations?: RestrictionViolation[] | null;
  missingRequirements?: MissingRequirement[] | null;
  processingTimeMs?: number;
}

export interface AgentStatusResponse {
  status: string;
  port: number;
  totalApplications: number;
  hasLearnedProfile: boolean;
  lastProfileUpdate?: string | null;
  activeProfileFile?: string | null;
  activeProfileVersion?: string | null;
  watchingFolder?: string | null;
  isWatching?: boolean;
}

export interface StoredCaptureError {
  httpStatus?: number;
  errorCode: string;
  error: string;
  company?: string | null;
  position?: string | null;
  location?: string | null;
  isDuplicate?: boolean;
  isClosed?: boolean;
  existingRecordId?: number | null;
  missingFields?: string[] | null;
  restrictionViolations?: RestrictionViolation[] | null;
  missingRequirements?: MissingRequirement[] | null;
  timestamp: string;
}
