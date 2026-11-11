Requirements:

Create a console agent, stack: .net.core 

should processs job desc from Linkedin or other job hunting page (text only or full HTML) from a file passed to the agent as a parameter
Example: "linkedin JD" 

Expose a rest method to allow JD posting from chrome extension

and generate tailored CV and cover letter in PDF format in the CV work folder (current folder)

should generate error if some required fields (such as a company name)are missed


Should process on launch (isolated method) existing CVs in docx/pdf/md formats and cover letters scanning the work folder to learn about master CV ( and cover letter templates 
inferred from  their file names)

Should tailor Master-files and templates to the JD in natural manner, like a human does theirselves

record in the app DB (SQLIte) company, CV filename, Cover letter file name. Company name and possible recruter name should be infered from the job desc page
create a folder in the work folder to hold all the related files: {Company}_{Posiition}_{date dd-mm-yyyy}

should required fields couldn't be extracted from job desc, method should return an error listing missed fields

should duplicate job desc detected, method should return an error blaming duplication



Store also metadata (just to include in DB schema, agent will store itself, need to return from model: position name, location, recruter, Date Generated, CV path, cover letter pat
Status: Applied, Interviewing, Rejected 
submition date/time 


.net Core console app 

File processing function structured based on MCP concepts

use google.genAI package (Google Gemini SDK) take my gemini API key from d:\prj\fancyapp\ and specifically D:\prj\FancyApp\Services\GeminiBookingParser.cs 


There is a requirement: Model should learn from previously created CVs, understand building blocks, templates, master-CV from file names. So, Agent should feed entire directory to the model, Model should request particular file reading via agent (MCP-like) interface


